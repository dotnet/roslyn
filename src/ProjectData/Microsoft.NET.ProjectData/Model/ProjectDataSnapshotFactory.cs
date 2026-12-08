// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;

namespace Microsoft.NET.ProjectData;

public static class ProjectDataSnapshotFactory
{
	private static readonly KeySchema PropertySchema = new(ProjectProperties.All);
	private static readonly KeySchema SourceFileMetadata = new([ProjectItems.Compile.Link], StringComparers.ItemMetadataName);
	private static readonly KeySchema MetadataReferenceMetadata = new(
		[ProjectItems.MetadataReference.Aliases, ProjectItems.MetadataReference.EmbedInteropTypes],
		StringComparers.ItemMetadataName);
	private static readonly KeySchema ProjectReferenceMetadata = new([ProjectItems.ProjectReference.ReferenceOutputAssembly], StringComparers.ItemMetadataName);
	private static readonly KeySchema EmbeddedResourceMetadata = new(
		[
			ProjectItems.EmbeddedResource.Generator,
			ProjectItems.EmbeddedResource.LastGenOutput,
			ProjectItems.EmbeddedResource.CustomToolNamespace,
			ProjectItems.EmbeddedResource.StronglyTypedLanguage,
		],
		StringComparers.ItemMetadataName);

	public static ImmutableArray<ProjectDataSnapshot> CreateSnapshots(ImmutableArray<CachedSliceData> slices, string? solutionPath = null)
	{
		if (slices.IsDefaultOrEmpty)
			return [];
		CachedSliceData? shared = slices.FirstOrDefault(static slice => slice.SliceDimensions.IsEmpty);
		CachedSliceData[] specific = [.. slices.Where(static slice => !slice.SliceDimensions.IsEmpty)];
		if (shared is not null && specific.Length > 0)
		{
			ProjectDataSnapshot sharedSnapshot = CreateSnapshot(shared, solutionPath);
			return [.. specific.Select(slice => Merge(sharedSnapshot, CreateSnapshot(slice, solutionPath)))];
		}

		return [.. slices.Select(slice => CreateSnapshot(slice, solutionPath))];
	}

	public static IReadOnlyList<string> ValidateRequiredData(ImmutableArray<ProjectDataSnapshot> snapshots)
		=> [.. snapshots.SelectMany(snapshot =>
		{
			string slice = snapshot.Dimensions.GetValueOrDefault(ProjectProperties.TargetFramework, "default");
			return ProjectProperties.Required
				.Where(property => !snapshot.Properties.TryGetValue(property, out _))
				.Select(property => $"property:{property} (slice:{slice})")
				.Concat(ProjectItems.RequiredItemTypes
					.Where(itemType => !snapshot.ItemsByType.ContainsKey(itemType))
					.Select(itemType => $"item:{itemType} (slice:{slice})"));
		})];

	public static ProjectDataSnapshot CreateSnapshot(CachedSliceData slice, string? solutionPath = null)
		=> new(
			slice.ProjectFilePath,
			slice.SliceDimensions,
			BuildProperties(slice.Properties, solutionPath),
			BuildItems(slice),
			slice.IsPrimary,
			slice.LastDesignTimeBuildSucceeded,
			slice.Capabilities);

	private static ProjectDataSnapshot Merge(ProjectDataSnapshot shared, ProjectDataSnapshot slice)
	{
		var items = shared.ItemsByType.ToBuilder();
		foreach ((string itemType, ImmutableArray<ProjectDataItem> values) in slice.ItemsByType)
			items[itemType] = items.TryGetValue(itemType, out ImmutableArray<ProjectDataItem> existing) ? existing.AddRange(values) : values;
		Dictionary<string, string> properties = shared.Properties.ToDictionary();
		foreach ((string key, string value) in slice.Properties)
			properties[key] = value;
		KeyValueCollection mergedProperties = slice.Properties.IsEmpty
			? shared.Properties
			: shared.Properties.IsEmpty ? slice.Properties : BuildCollection(shared.Properties.Schema, properties);
		ImmutableArray<string> capabilities = shared.Capabilities.IsDefaultOrEmpty
			? slice.Capabilities.IsDefault ? [] : slice.Capabilities
			: slice.Capabilities.IsDefaultOrEmpty
				? shared.Capabilities
				: [.. shared.Capabilities.Concat(slice.Capabilities).Distinct(StringComparers.Capabilities).OrderBy(static value => value, StringComparers.Capabilities)];
		return new(
			slice.ProjectPath,
			slice.Dimensions,
			mergedProperties,
			items.ToImmutable(),
			slice.IsPrimary,
			slice.LastDesignTimeBuildSucceeded || shared.LastDesignTimeBuildSucceeded,
			capabilities);
	}

	private static KeyValueCollection BuildProperties(ImmutableDictionary<string, string> source, string? solutionPath)
	{
		Dictionary<string, string> values = new(source, StringComparers.PropertyName);
		if (string.IsNullOrEmpty(solutionPath))
			values.Remove(ProjectProperties.SolutionPath);
		else
			values[ProjectProperties.SolutionPath] = solutionPath;
		return BuildCollection(PropertySchema, values);
	}

	private static KeyValueCollection BuildCollection(KeySchema baseSchema, IReadOnlyDictionary<string, string> values)
	{
		string[] extras = [.. values.Keys.Where(key => !baseSchema.TryGetIndex(key, out _))];
		KeySchema schema = extras.Length == 0
			? baseSchema
			: new([.. Enumerable.Range(0, baseSchema.Count).Select(baseSchema.GetKey), .. extras]);
		string?[] result = new string?[schema.Count];
		foreach ((string key, string value) in values)
		{
			if (schema.TryGetIndex(key, out int index))
				result[index] = value;
		}

		return new(schema, ImmutableArray.Create(result));
	}

	private static ImmutableDictionary<string, ImmutableArray<ProjectDataItem>> BuildItems(CachedSliceData slice)
	{
		var items = ImmutableDictionary.CreateBuilder<string, ImmutableArray<ProjectDataItem>>(StringComparers.ItemType);
		items[ProjectItems.Compile.ItemType] = Convert(slice.SourceFiles, static file => Item(file.FilePath, SourceFileMetadata, file.Link));
		items[ProjectItems.MetadataReference.ItemType] = Convert(slice.MetadataReferences, static reference => Item(
			reference.FilePath,
			MetadataReferenceMetadata,
			reference.Aliases.IsDefaultOrEmpty ? null : string.Join(",", reference.Aliases),
			reference.EmbedInteropTypes ? "" : null));
		items[ProjectItems.AnalyzerReference] = Simple(slice.AnalyzerReferences);
		items[ProjectItems.AnalyzerConfigFile] = Simple(slice.AnalyzerConfigFiles);
		items[ProjectItems.AdditionalFile] = Simple(slice.AdditionalFiles);
		items[ProjectItems.EmbeddedResource.ItemType] = Convert(slice.EmbeddedResources, static resource => Item(
			resource.FilePath,
			EmbeddedResourceMetadata,
			resource.Generator,
			resource.LastGenOutput,
			resource.CustomToolNamespace,
			resource.StronglyTypedLanguage));
		items[ProjectItems.ProjectReference.ItemType] = Convert(slice.ProjectReferences, static reference => Item(
			reference.FilePath,
			ProjectReferenceMetadata,
			reference.ReferenceOutputAssembly?.ToString().ToLowerInvariant()));
		items[ProjectItems.CommandLineArgument] = Simple(slice.CommandLineArguments);
		return items.ToImmutable();
	}

	private static ImmutableArray<ProjectDataItem> Convert<T>(ImmutableArray<T> source, Func<T, ProjectDataItem> convert)
		=> source.IsDefaultOrEmpty ? [] : [.. source.Select(convert)];

	private static ImmutableArray<ProjectDataItem> Simple(ImmutableArray<string> paths)
		=> paths.IsDefaultOrEmpty ? [] : [.. paths.Select(static path => new ProjectDataItem(path, KeyValueCollection.Empty))];

	private static ProjectDataItem Item(string path, KeySchema schema, params string?[] values)
		=> new(path, new(schema, ImmutableArray.Create(values)));
}
