// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text.Json;
using Microsoft.Build.Framework;
using NuGet.Versioning;

namespace Microsoft.NET.ProjectData.Tasks;

public sealed class ValidateProjectDataPackagesTask : Microsoft.Build.Utilities.Task
{
	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	public string AssetsFile { get; set; } = string.Empty;

	public string TargetFramework { get; set; } = string.Empty;

	public string TargetFrameworkMoniker { get; set; } = string.Empty;

	public bool ManagePackageVersionsCentrally { get; set; }

	public bool CentralPackageTransitivePinningEnabled { get; set; }

	public ITaskItem[] PackageReferences { get; set; } = [];

	public ITaskItem[] PackageVersions { get; set; } = [];

	public ITaskItem[] ResolvedPackages { get; set; } = [];

	private bool PinningEnabled => this.ManagePackageVersionsCentrally && this.CentralPackageTransitivePinningEnabled;

	public override bool Execute()
	{
		Dictionary<string, ITaskItem> resolved = this.GetResolvedPackages();
		var centralVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (ITaskItem item in this.PackageVersions)
		{
			string version = item.GetMetadata("Version");
			if (!string.IsNullOrWhiteSpace(item.ItemSpec) && !string.IsNullOrWhiteSpace(version))
				centralVersions[item.ItemSpec] = version;
		}

		RestoreGraph? restored = this.ReadRestoreGraph();
		var currentIds = new HashSet<string>(this.PackageReferences.Select(static item => item.ItemSpec), StringComparer.OrdinalIgnoreCase);
		List<string>[] errors = [[], [], [], [], [], []];
		foreach (ITaskItem reference in this.PackageReferences)
		{
			if (reference.GetMetadata("IsImplicitlyDefined").Equals("true", StringComparison.OrdinalIgnoreCase))
				continue;
			string id = reference.ItemSpec;
			if (!resolved.TryGetValue(id, out ITaskItem? package))
			{
				errors[0].Add(id);
				continue;
			}

			string requested = this.RequestedVersion(reference, centralVersions);
			if (string.IsNullOrWhiteSpace(requested))
			{
				errors[1].Add(id);
				continue;
			}

			if (!VersionRange.TryParse(requested, out VersionRange? requestedRange))
			{
				errors[2].Add($"{id} (invalid requested version '{requested}')");
				continue;
			}

			if (restored is null)
			{
				string? versionError = ResolvedVersionError(id, requested, ResolvedVersion(package), requestedRange);
				if (versionError is not null)
					errors[2].Add(versionError);
				continue;
			}

			if (!restored.Direct.TryGetValue(id, out string? restoredRequest))
				errors[3].Add($"{id} (current request '{requested}', missing from restored requests)");
			else if (!Equivalent(requested, restoredRequest))
				errors[3].Add($"{id} (current request '{requested}', restored request '{restoredRequest}')");
			else if (restored.Assets.TryGetValue(id, out AssetSelection restoredAssets))
			{
				AssetSelection currentAssets = CurrentAssets(reference);
				if (currentAssets != restoredAssets)
					errors[3].Add($"{id} (current assets '{currentAssets}', restored assets '{restoredAssets}')");
			}

			string? resolvedError = ResolvedVersionError(id, requested, ResolvedVersion(package), requestedRange);
			if (resolvedError is not null)
				errors[2].Add(resolvedError);
		}

		if (this.PinningEnabled && restored is not null)
		{
			var active = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach ((string id, string requested) in centralVersions)
			{
				if (currentIds.Contains(id) ||
					!restored.Resolved.TryGetValue(id, out string? resolvedVersion) ||
					(!restored.CentralTransitive.ContainsKey(id) &&
						restored.CentralVersions.TryGetValue(id, out string? oldVersion) &&
						Equivalent(requested, oldVersion)))
				{
					continue;
				}

				active[id] = requested;
				string? versionError = VersionError(id, requested, resolvedVersion);
				if (versionError is not null)
					errors[4].Add(versionError);
			}

			foreach ((string id, string requested) in active)
			{
				if (!restored.CentralTransitive.TryGetValue(id, out string? oldRequest))
					errors[5].Add($"{id} (current request '{requested}', missing from restored central transitive requests)");
				else if (!Equivalent(requested, oldRequest))
					errors[5].Add($"{id} (current request '{requested}', restored request '{oldRequest}')");
			}

			foreach ((string id, string request) in restored.CentralTransitive)
				if (!active.ContainsKey(id))
					errors[5].Add($"{id} (restored request '{request}', no current active central transitive pin)");
		}

		if (restored is not null)
		{
			foreach ((string id, string request) in restored.Direct)
				if (!currentIds.Contains(id) && !restored.AutoReferenced.Contains(id))
					errors[3].Add($"{id} (restored request '{request}', no current PackageReference)");
		}

		string[] messages =
		[
			"restore graph does not contain declared PackageReference items: {0}. Run restore successfully before ProjectDataBuild.",
			"declared PackageReference items have no evaluated version request: {0}. Restore may be stale or central package version metadata may be missing. Run restore successfully before ProjectDataBuild.",
			"declared PackageReference versions are not satisfied by the restore graph: {0}. Run restore successfully before ProjectDataBuild.",
			"declared PackageReference requests differ from the restore graph: {0}. Run restore successfully before ProjectDataBuild.",
			"central transitive package version requests are not satisfied by the restore graph: {0}. Run restore successfully before ProjectDataBuild.",
			"central transitive package version requests differ from the restore graph: {0}. Run restore successfully before ProjectDataBuild.",
		];
		for (int i = 0; i < errors.Length; i++)
		{
			if (errors[i].Count > 0)
				this.Log.LogError($"ProjectData: cannot write project data for '{this.ProjectFilePath}' because {string.Format(messages[i], string.Join("; ", errors[i].OrderBy(static value => value, StringComparer.OrdinalIgnoreCase)))}");
		}

		if (restored?.PinningEnabled is bool restoredPinning && restoredPinning != this.CentralPackageTransitivePinningEnabled)
		{
			this.Log.LogError(
				"ProjectData: cannot write project data for '{0}' because central transitive package pinning mode differs from the restore graph: current '{1}', restored '{2}'. Run restore successfully before ProjectDataBuild.",
				this.ProjectFilePath, this.CentralPackageTransitivePinningEnabled, restoredPinning);
		}

		return !this.Log.HasLoggedErrors;
	}

	private Dictionary<string, ITaskItem> GetResolvedPackages()
	{
		var result = new Dictionary<string, ITaskItem>(StringComparer.OrdinalIgnoreCase);
		foreach (ITaskItem package in this.ResolvedPackages)
		{
			string id = package.GetMetadata("Name");
			if (string.IsNullOrWhiteSpace(id))
				id = SlashPart(package.ItemSpec, before: true);
			if (!string.IsNullOrWhiteSpace(id))
				result[id] = package;
			string path = package.GetMetadata("Path");
			if (string.IsNullOrWhiteSpace(path))
				this.Log.LogError("ProjectData: cannot write project data for '{0}' because resolved package '{1}' has no package path. Run restore successfully before ProjectDataBuild.", this.ProjectFilePath, package.ItemSpec);
			else if (!Directory.Exists(path))
				this.Log.LogError("ProjectData: cannot write project data for '{0}' because package files are missing: {1} at {2}. Run restore successfully before ProjectDataBuild.", this.ProjectFilePath, package.ItemSpec, path);
		}

		return result;
	}

	private RestoreGraph? ReadRestoreGraph()
	{
		if (string.IsNullOrWhiteSpace(this.AssetsFile) || string.IsNullOrWhiteSpace(this.TargetFramework))
			return null;
		try
		{
			using JsonDocument document = JsonDocument.Parse(File.OpenRead(this.AssetsFile));
			if (!Property(document.RootElement, "project", out JsonElement project) ||
				!Property(project, "frameworks", out JsonElement frameworks) ||
				!Property(frameworks, this.TargetFramework, out JsonElement framework))
			{
				this.Log.LogError(
					"ProjectData: cannot write project data for '{0}' because restore graph '{1}' does not contain dependency requests for target framework '{2}'. Run restore successfully before ProjectDataBuild.",
					this.ProjectFilePath, this.AssetsFile, this.TargetFramework);
				return null;
			}

			if (!this.RequireObject(framework, $"target framework '{this.TargetFramework}'"))
				return null;
			bool? pinning = this.ManagePackageVersionsCentrally ? this.ReadPinning(project) : null;
			if (this.ManagePackageVersionsCentrally && pinning is null)
				return null;
			var direct = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			var assets = new Dictionary<string, AssetSelection>(StringComparer.OrdinalIgnoreCase);
			var autoReferenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (Property(framework, "dependencies", out JsonElement dependencies))
			{
				if (!this.RequireObject(dependencies, $"dependency requests for target framework '{this.TargetFramework}'"))
					return null;
				foreach (JsonProperty dependency in dependencies.EnumerateObject())
				{
					if (!StringProperty(dependency.Value, "target", out string target))
						return this.AssetsError<RestoreGraph>($"dependency request '{dependency.Name}' for target framework '{this.TargetFramework}' has no string target");
					if (!target.Equals("Package", StringComparison.OrdinalIgnoreCase))
						continue;
					if (!StringProperty(dependency.Value, "version", out string version) || string.IsNullOrWhiteSpace(version))
						return this.AssetsError<RestoreGraph>($"package dependency request '{dependency.Name}' for target framework '{this.TargetFramework}' has no string version");
					if (BooleanProperty(dependency.Value, "autoReferenced", out bool auto) && auto)
						autoReferenced.Add(dependency.Name);
					if (!this.ReadAssets(dependency, out AssetSelection selection))
						return null;
					direct[dependency.Name] = version;
					assets[dependency.Name] = selection;
				}
			}

			Dictionary<string, string>? centralVersions = this.ReadCentralVersions(framework);
			Dictionary<string, string>? centralTransitive = this.ReadCentralTransitive(document.RootElement, direct);
			Dictionary<string, string>? resolved = this.ReadResolved(document.RootElement);
			return centralVersions is null || centralTransitive is null || resolved is null
				? null
				: new(direct, assets, autoReferenced, centralVersions, centralTransitive, resolved, pinning);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
		{
			this.AssetsError(ex.Message);
			return null;
		}
	}

	private bool ReadAssets(JsonProperty dependency, out AssetSelection selection)
	{
		PackageAssetFlags include = PackageAssetFlags.All;
		PackageAssetFlags suppressParent = AssetSelection.DefaultSuppressParent;
		if (!this.ReadAssetFlag(dependency, "include", "include assets", PackageAssetFlags.All, out include) ||
			!this.ReadAssetFlag(dependency, "suppressParent", "private assets", AssetSelection.DefaultSuppressParent, out suppressParent))
		{
			selection = default;
			return false;
		}

		selection = new(include, suppressParent);
		return true;
	}

	private bool ReadAssetFlag(JsonProperty dependency, string propertyName, string label, PackageAssetFlags defaultValue, out PackageAssetFlags flags)
	{
		if (!Property(dependency.Value, propertyName, out JsonElement value))
		{
			flags = defaultValue;
			return true;
		}

		if (value.ValueKind != JsonValueKind.String)
		{
			this.AssetsError($"package dependency request '{dependency.Name}' for target framework '{this.TargetFramework}' has no string {label}");
			flags = default;
			return false;
		}

		flags = AssetFlags(value.GetString(), defaultValue, ',', expandBuildTransitive: false);
		return true;
	}

	private bool? ReadPinning(JsonElement project)
	{
		if (!Property(project, "restore", out JsonElement restore))
			return this.AssetsError<bool?>("restore settings do not contain central transitive package pinning mode");
		if (!this.RequireObject(restore, "restore settings"))
			return null;
		if (!Property(restore, "CentralPackageTransitivePinningEnabled", out JsonElement value))
			return false;
		if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
			return this.AssetsError<bool?>("central transitive package pinning mode in restore settings must be a JSON boolean");
		return value.GetBoolean();
	}

	private Dictionary<string, string>? ReadCentralVersions(JsonElement framework)
	{
		var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (!this.PinningEnabled || !Property(framework, "centralPackageVersions", out JsonElement versions))
			return result;
		if (!this.RequireObject(versions, $"central package versions for target framework '{this.TargetFramework}'"))
			return null;
		foreach (JsonProperty version in versions.EnumerateObject())
		{
			if (version.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(version.Value.GetString()))
				return this.AssetsError<Dictionary<string, string>>($"central package version '{version.Name}' for target framework '{this.TargetFramework}' has no string version");
			result[version.Name] = version.Value.GetString()!;
		}

		return result;
	}

	private Dictionary<string, string>? ReadCentralTransitive(JsonElement root, IReadOnlyDictionary<string, string> direct)
	{
		var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (!this.PinningEnabled || !Property(root, "centralTransitiveDependencyGroups", out JsonElement groups))
			return result;
		if (!this.RequireObject(groups, "central transitive dependency groups"))
			return null;
		if (!this.FrameworkGroup(groups, out JsonElement group))
			return result;
		if (!this.RequireObject(group, $"central transitive dependency group for target framework '{this.TargetFramework}'"))
			return null;
		foreach (JsonProperty dependency in group.EnumerateObject())
		{
			if (direct.ContainsKey(dependency.Name))
				continue;
			if (!StringProperty(dependency.Value, "version", out string version) || string.IsNullOrWhiteSpace(version))
				return this.AssetsError<Dictionary<string, string>>($"central transitive dependency request '{dependency.Name}' for target framework '{this.TargetFramework}' has no string version");
			result[dependency.Name] = version;
		}

		return result;
	}

	private Dictionary<string, string>? ReadResolved(JsonElement root)
	{
		var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (!this.PinningEnabled)
			return result;
		if (!Property(root, "targets", out JsonElement targets))
			return this.AssetsError<Dictionary<string, string>>("resolved target graphs must be a JSON object");
		if (!this.RequireObject(targets, "resolved target graphs"))
			return null;
		if (!this.FrameworkGroup(targets, out JsonElement target))
			return this.AssetsError<Dictionary<string, string>>($"resolved target graphs do not contain target framework '{this.TargetFramework}'");
		if (!this.RequireObject(target, $"resolved target graph for target framework '{this.TargetFramework}'"))
			return null;
		foreach (JsonProperty dependency in target.EnumerateObject())
		{
			if (!StringProperty(dependency.Value, "type", out string type))
				return this.AssetsError<Dictionary<string, string>>($"resolved dependency '{dependency.Name}' for target framework '{this.TargetFramework}' has no string type");
			if (!type.Equals("package", StringComparison.OrdinalIgnoreCase))
				continue;
			int slash = dependency.Name.LastIndexOf('/');
			if (slash <= 0 || slash == dependency.Name.Length - 1)
				return this.AssetsError<Dictionary<string, string>>($"resolved package identity '{dependency.Name}' for target framework '{this.TargetFramework}' has no concrete version");
			result[dependency.Name.Substring(0, slash)] = dependency.Name.Substring(slash + 1);
		}

		return result;
	}

	private bool FrameworkGroup(JsonElement groups, out JsonElement group)
		=> (!string.IsNullOrWhiteSpace(this.TargetFrameworkMoniker) && Property(groups, this.TargetFrameworkMoniker, out group)) ||
			Property(groups, this.TargetFramework, out group);

	private bool RequireObject(JsonElement value, string subject)
	{
		if (value.ValueKind == JsonValueKind.Object)
			return true;
		this.AssetsError($"{subject} must be a JSON object");
		return false;
	}

	private T? AssetsError<T>(string message)
	{
		this.AssetsError(message);
		return default;
	}

	private void AssetsError(string message)
		=> this.Log.LogError(
			"ProjectData: cannot write project data for '{0}' because restore graph '{1}' could not be read: {2}. Run restore successfully before ProjectDataBuild.",
			this.ProjectFilePath, this.AssetsFile, message);

	private string RequestedVersion(ITaskItem reference, IReadOnlyDictionary<string, string> centralVersions)
	{
		string versionOverride = reference.GetMetadata("VersionOverride");
		if (this.ManagePackageVersionsCentrally && !string.IsNullOrWhiteSpace(versionOverride))
			return versionOverride;
		string version = reference.GetMetadata("Version");
		if (!string.IsNullOrWhiteSpace(version))
			return version;
		return this.ManagePackageVersionsCentrally && centralVersions.TryGetValue(reference.ItemSpec, out string? centralVersion) ? centralVersion : "";
	}

	private static bool Property(JsonElement element, string name, out JsonElement value)
	{
		if (element.ValueKind == JsonValueKind.Object)
			foreach (JsonProperty property in element.EnumerateObject())
				if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
				{
					value = property.Value;
					return true;
				}

		value = default;
		return false;
	}

	private static bool StringProperty(JsonElement element, string name, out string value)
		=> Scalar(element, name, JsonValueKind.String, static property => property.GetString() ?? "", out value);

	private static bool BooleanProperty(JsonElement element, string name, out bool value)
		=> Scalar(element, name, JsonValueKind.True, static property => property.GetBoolean(), out value, JsonValueKind.False);

	private static bool Scalar<T>(JsonElement element, string name, JsonValueKind kind, Func<JsonElement, T> convert, out T value, JsonValueKind alternateKind = JsonValueKind.Undefined)
	{
		if (Property(element, name, out JsonElement property) && (property.ValueKind == kind || property.ValueKind == alternateKind))
		{
			value = convert(property);
			return true;
		}

		value = default!;
		return false;
	}

	private static string? VersionError(string id, string requested, string resolved)
	{
		if (!VersionRange.TryParse(requested, out VersionRange? range))
			return $"{id} (invalid requested version '{requested}')";
		return ResolvedVersionError(id, requested, resolved, range);
	}

	private static string? ResolvedVersionError(string id, string requested, string resolved, VersionRange range)
	{
		if (!NuGetVersion.TryParse(resolved, out NuGetVersion? version))
			return $"{id} (requested '{requested}', invalid resolved version '{resolved}')";
		return !range.Satisfies(version) || (range.Float is not null && !range.Float.Satisfies(version))
			? $"{id} (requested '{requested}', resolved '{resolved}')"
			: null;
	}

	private static bool Equivalent(string left, string right)
		=> VersionRange.TryParse(left, out VersionRange? leftRange) && VersionRange.TryParse(right, out VersionRange? rightRange) && leftRange.Equals(rightRange);

	private static AssetSelection CurrentAssets(ITaskItem reference)
	{
		PackageAssetFlags include = AssetFlags(reference.GetMetadata("IncludeAssets"), PackageAssetFlags.All, ';', expandBuildTransitive: true);
		PackageAssetFlags exclude = AssetFlags(reference.GetMetadata("ExcludeAssets"), PackageAssetFlags.None, ';', expandBuildTransitive: true);
		PackageAssetFlags privateAssets = AssetFlags(reference.GetMetadata("PrivateAssets"), AssetSelection.DefaultSuppressParent, ';', expandBuildTransitive: true);
		return new(include & ~exclude, privateAssets);
	}

	private static PackageAssetFlags AssetFlags(string? value, PackageAssetFlags defaultValue, char separator, bool expandBuildTransitive)
	{
		if (string.IsNullOrWhiteSpace(value))
			return defaultValue;
		PackageAssetFlags result = 0;
		bool found = false;
		foreach (string part in value.Split([separator], StringSplitOptions.RemoveEmptyEntries))
		{
			string token = part.Trim();
			if (token.Length == 0)
				continue;
			found = true;
			if (AssetNames.TryGetValue(token, out PackageAssetFlags flag))
				result |= flag;
			if (expandBuildTransitive && token.Equals("buildtransitive", StringComparison.OrdinalIgnoreCase))
				result |= PackageAssetFlags.Build;
		}

		return found ? result : defaultValue;
	}

	private static string ResolvedVersion(ITaskItem package)
	{
		string version = package.GetMetadata("Version");
		return string.IsNullOrWhiteSpace(version) ? SlashPart(package.ItemSpec, before: false) : version;
	}

	private static string SlashPart(string identity, bool before)
	{
		int slash = identity.LastIndexOf('/');
		return before
			? slash >= 0 ? identity.Substring(0, slash) : identity
			: slash >= 0 ? identity.Substring(slash + 1) : "";
	}

	private static readonly Dictionary<string, PackageAssetFlags> AssetNames = new(StringComparer.OrdinalIgnoreCase)
	{
		["all"] = PackageAssetFlags.All,
		["runtime"] = PackageAssetFlags.Runtime,
		["compile"] = PackageAssetFlags.Compile,
		["build"] = PackageAssetFlags.Build,
		["contentfiles"] = PackageAssetFlags.ContentFiles,
		["native"] = PackageAssetFlags.Native,
		["analyzers"] = PackageAssetFlags.Analyzers,
		["buildtransitive"] = PackageAssetFlags.BuildTransitive,
	};

	private sealed record RestoreGraph(
		Dictionary<string, string> Direct,
		Dictionary<string, AssetSelection> Assets,
		HashSet<string> AutoReferenced,
		Dictionary<string, string> CentralVersions,
		Dictionary<string, string> CentralTransitive,
		Dictionary<string, string> Resolved,
		bool? PinningEnabled);

	[Flags]
	private enum PackageAssetFlags
	{
		None = 0,
		Runtime = 1 << 0,
		Compile = 1 << 1,
		Build = 1 << 2,
		ContentFiles = 1 << 3,
		Native = 1 << 4,
		Analyzers = 1 << 5,
		BuildTransitive = 1 << 6,
		All = Runtime | Compile | Build | ContentFiles | Native | Analyzers | BuildTransitive,
	}

	private readonly record struct AssetSelection(PackageAssetFlags Include, PackageAssetFlags SuppressParent)
	{
		public const PackageAssetFlags DefaultSuppressParent = PackageAssetFlags.Build | PackageAssetFlags.ContentFiles | PackageAssetFlags.Analyzers;

		public override string ToString() => $"include={this.Include}; private={this.SuppressParent}";
	}
}
