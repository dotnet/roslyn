// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using ItemDef = (string Name, string Description, bool Required, System.Collections.Generic.List<string> Metadata);
using PropertyDef = (string Name, string Description);
using SectionDef = (string Name, string Description, string? ItemType);
using UnicodeCategory = System.Globalization.UnicodeCategory;

namespace Microsoft.NET.ProjectData.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class DataModelSchemaGenerator : IIncrementalGenerator
{
	private const string SchemaFileName = "project-data-schema.json";
	private static readonly DiagnosticDescriptor InvalidSchema = new(
		"PDG001", "Invalid ProjectData schema", "ProjectData schema '{0}' is invalid: {1}",
		"ProjectData", DiagnosticSeverity.Error, isEnabledByDefault: true);
	private static readonly HashSet<string> Keywords = new(
		"abstract as base bool break byte case catch char checked class const continue decimal default delegate do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int interface internal is lock long namespace new null object operator out override params private protected public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while".Split(' '),
		StringComparer.Ordinal);
	private static readonly string[] FormatFields =
		"hashHeaderPrefix sliceSeparator sectionOpen sectionClose commentChar projectHeaderPrefix languagePrefix primaryMarker lastDtbSucceededMarker".Split(' ');

	public void Initialize(IncrementalGeneratorInitializationContext context)
	{
		context.RegisterSourceOutput(context.AdditionalTextsProvider.Collect().Combine(context.CompilationProvider), static (output, input) =>
		{
			ImmutableArray<AdditionalText> files = input.Left
				.Where(static file => Path.GetFileName(file.Path).Equals(SchemaFileName, StringComparison.OrdinalIgnoreCase))
				.ToImmutableArray();
			if (files.Length != 1)
			{
				bool missing = files.IsEmpty;
				Report(
					output,
					missing ? SchemaFileName : files[1].Path,
					null,
					missing ? "the required schema additional file was not provided." : $"multiple additional files named '{SchemaFileName}' were provided.");
				return;
			}

			AdditionalText file = files[0];
			SourceText? text = null;
			Schema schema;
			try
			{
				text = file.GetText(output.CancellationToken);
				if (text is null)
				{
					Report(output, file.Path, null, "the schema file could not be read.");
					return;
				}

				schema = Parse(text.ToString());
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Report(output, file.Path, null, $"the schema file could not be read: {ex.Message}");
				return;
			}
			catch (JsonException ex)
			{
				Report(output, file.Path, text, $"the file does not contain valid JSON (line {ex.LineNumber.GetValueOrDefault() + 1}, byte {ex.BytePositionInLine.GetValueOrDefault() + 1}).");
				return;
			}
			catch (InvalidDataException ex)
			{
				Report(output, file.Path, text, ex.Message);
				return;
			}

			string ns = input.Right.AssemblyName == "CSDevKit" ? "CSDevKit.Contracts.DataModel" : input.Right.AssemblyName ?? "";
			Add(output, "ProjectProperties.g.cs", ProjectProperties(schema, ns));
			Add(output, "ProjectItems.g.cs", ProjectItems(schema, ns));
			Add(output, "CacheFormat.g.cs", CacheFormat(schema, ns));
			Add(output, "PathSentinels.g.cs", PathSentinels(schema.Sentinels, ns));
			if (input.Right.GetTypeByMetadataName($"{ns}.KeyValueCollection") is not null)
				Add(output, "TypedProperties.g.cs", TypedProperties(schema, ns));
		});
	}

	private static void Add(SourceProductionContext context, string name, string source) => context.AddSource(name, SourceText.From(source, Encoding.UTF8, SourceHashAlgorithm.Sha256));

	private static void Report(SourceProductionContext context, string path, SourceText? text, string detail)
	{
		Location location = text is null ? Location.None : Location.Create(path, new(0, 0), new(new(0, 0), new(0, 0)));
		context.ReportDiagnostic(Diagnostic.Create(InvalidSchema, location, path, detail));
	}

	private static Schema Parse(string json)
	{
		using JsonDocument document = JsonDocument.Parse(json);
		JsonElement root = Object(document.RootElement, "the schema root");
		JsonElement properties = Object(Required(root, "properties", "properties"), "'properties'");
		var propertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		List<PropertyDef> required = Properties(Required(properties, "required", "properties.required", JsonValueKind.Array), "properties.required", propertyNames);
		List<PropertyDef> optional = Properties(Required(properties, "optional", "properties.optional", JsonValueKind.Array), "properties.optional", propertyNames);
		if (required.Count + optional.Count == 0)
			throw Invalid("Field 'properties' must define at least one property.");
		List<ItemDef> items = Items(Object(Required(root, "items", "items"), "'items'"));
		CacheFormatDef format = Format(Object(Required(root, "cacheFormat", "cacheFormat"), "'cacheFormat'"), new(items.Select(static item => item.Name), StringComparer.Ordinal));
		return new(required, optional, items, format, Sentinels(Object(Required(root, "pathSentinels", "pathSentinels"), "'pathSentinels'")));
	}

	private static List<PropertyDef> Properties(JsonElement array, string path, HashSet<string> names)
	{
		List<PropertyDef> result = [];
		int index = 0;
		foreach (JsonElement value in array.EnumerateArray())
		{
			string itemPath = $"{path}[{index++}]";
			JsonElement property = Object(value, $"field '{itemPath}'");
			string name = String(property, "name", itemPath, identifier: true)!;
			if (name is "ProjectProperties" or "Required" or "All" or "TypedProperties" or "inner")
				throw Invalid($"Field '{itemPath}.name' cannot be '{name}' because that name is reserved by the generated ProjectProperties or TypedProperties type.");
			if (!names.Add(name))
				throw Invalid($"Property name '{name}' is duplicated across 'properties.required' and 'properties.optional'.");
			_ = String(property, "value", itemPath, optional: true);
			result.Add((name, String(property, "description", itemPath, optional: true, allowEmpty: true) ?? ""));
		}

		return result;
	}

	private static List<ItemDef> Items(JsonElement element)
	{
		List<ItemDef> result = [];
		var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (JsonProperty property in element.EnumerateObject())
		{
			string path = $"items.{property.Name}";
			Identifier(property.Name, "Item name");
			if (property.Name is "ProjectItems" or "AllItemTypes" or "RequiredItemTypes" or "AllMetadata" or "MetadataByItemType")
				throw Invalid($"Item name '{property.Name}' is reserved by the generated ProjectItems type.");
			if (!names.Add(property.Name))
				throw Invalid($"Item name '{property.Name}' is duplicated.");
			JsonElement item = Object(property.Value, $"field '{path}'");
			result.Add((property.Name, String(item, "description", path, optional: true, allowEmpty: true) ?? "", Boolean(item, "required", path), Metadata(item, path, property.Name)));
		}

		if (result.Count == 0)
			throw Invalid("Field 'items' must define at least one item.");
		return result;
	}

	private static List<string> Metadata(JsonElement item, string path, string itemName)
	{
		if (!item.TryGetProperty("metadata", out JsonElement array))
			return [];
		Kind(array, JsonValueKind.Array, $"field '{path}.metadata'");
		List<string> result = [];
		var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var members = new HashSet<string>(StringComparer.Ordinal) { "ItemType", itemName };
		int index = 0;
		foreach (JsonElement value in array.EnumerateArray())
		{
			string itemPath = $"{path}.metadata[{index++}]";
			string name = String(value, itemPath);
			if (!names.Add(name))
				throw Invalid($"Metadata name '{name}' is duplicated in field '{path}.metadata'.");
			string member = Pascal(name);
			Identifier(member, $"Field '{itemPath}'");
			if (!members.Add(member))
				throw Invalid($"Field '{itemPath}' produces duplicate generated member name '{member}'.");
			result.Add(name);
		}

		return result;
	}

	private static CacheFormatDef Format(JsonElement element, HashSet<string> itemNames)
	{
		string version = String(element, "versionHeader", "cacheFormat")!;
		if (!ValidVersion(version))
			throw Invalid("Field 'cacheFormat.versionHeader' must have the form 'version=<major>[.<minor>]' using non-negative integers.");
		var values = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (string field in FormatFields)
			values.Add(field, String(element, field, "cacheFormat")!);
		if (values["commentChar"].Length != 1)
			throw Invalid("Field 'cacheFormat.commentChar' must contain exactly one character.");
		foreach ((string left, string right) in new[] { ("sectionOpen", "sectionClose"), ("projectHeaderPrefix", "languagePrefix"), ("primaryMarker", "lastDtbSucceededMarker") })
			if (values[left] == values[right])
				throw Invalid($"Fields 'cacheFormat.{left}' and 'cacheFormat.{right}' must be different.");
		List<SectionDef> sections = [];
		var names = new HashSet<string>(StringComparer.Ordinal);
		var members = new HashSet<string>(StringComparer.Ordinal) { "Sections", "All", "MetadataBySection" };
		int index = 0;
		foreach (JsonElement value in Required(element, "sections", "cacheFormat.sections", JsonValueKind.Array).EnumerateArray())
		{
			string path = $"cacheFormat.sections[{index++}]";
			JsonElement section = Object(value, $"field '{path}'");
			string name = String(section, "name", path)!;
			string member = Pascal(name);
			Identifier(member, $"Field '{path}.name'");
			if (!names.Add(name))
				throw Invalid($"Section name '{name}' is duplicated in field 'cacheFormat.sections'.");
			if (!members.Add(member))
				throw Invalid($"Field '{path}.name' produces duplicate generated member name '{member}'.");
			string? itemType = String(section, "itemType", path, optional: true);
			if (itemType is not null && !itemNames.Contains(itemType))
				throw Invalid($"Field '{path}.itemType' references unknown item type '{itemType}'.");
			sections.Add((name, String(section, "description", path, optional: true, allowEmpty: true) ?? "", itemType));
		}

		if (sections.Count == 0)
			throw Invalid("Field 'cacheFormat.sections' must define at least one section.");
		return new(version, values, sections);
	}

	private static List<(string Name, string Value)> Sentinels(JsonElement element)
	{
		List<(string Name, string Value)> result = [];
		var names = new HashSet<string>(StringComparer.Ordinal) { "PathSentinels" };
		var values = new HashSet<string>(StringComparer.Ordinal);
		foreach (JsonProperty property in element.EnumerateObject())
		{
			if (property.Name.StartsWith("$", StringComparison.Ordinal))
				continue;
			string member = Pascal(property.Name);
			Identifier(member, "Path sentinel name");
			if (!names.Add(member))
				throw Invalid($"Path sentinel name '{property.Name}' produces duplicate generated member name '{member}'.");
			string value = String(property.Value, $"pathSentinels.{property.Name}");
			if (!values.Add(value))
				throw Invalid($"Path sentinel value '{value}' is duplicated.");
			result.Add((property.Name, value));
		}

		if (result.Count == 0)
			throw Invalid("Field 'pathSentinels' must define at least one sentinel.");
		return result;
	}

	private static JsonElement Required(JsonElement parent, string name, string path, JsonValueKind kind = JsonValueKind.Object)
	{
		if (!parent.TryGetProperty(name, out JsonElement value))
			throw Invalid($"Required field '{path}' is missing.");
		return Kind(value, kind, $"field '{path}'");
	}

	private static JsonElement Object(JsonElement value, string subject)
	{
		Kind(value, JsonValueKind.Object, subject);
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (JsonProperty property in value.EnumerateObject())
			if (!names.Add(property.Name))
				throw Invalid($"{Pascal(subject)} contains duplicate field '{property.Name}'.");
		return value;
	}

	private static JsonElement Kind(JsonElement value, JsonValueKind kind, string subject)
	{
		if (value.ValueKind != kind)
			throw Invalid($"{Pascal(subject)} must be a JSON {KindName(kind)}, but found {KindName(value.ValueKind)}.");
		return value;
	}

	private static string? String(JsonElement parent, string name, string path, bool optional = false, bool identifier = false, bool allowEmpty = false)
	{
		if (!parent.TryGetProperty(name, out JsonElement value))
		{
			if (optional)
				return null;
			throw Invalid($"Required field '{path}.{name}' is missing.");
		}

		string result = String(value, $"{path}.{name}", allowEmpty);
		if (identifier)
			Identifier(result, $"Field '{path}.{name}'");
		return result;
	}

	private static string String(JsonElement value, string path, bool allowEmpty = false)
	{
		Kind(value, JsonValueKind.String, $"field '{path}'");
		string? result = value.GetString();
		if (!allowEmpty && string.IsNullOrWhiteSpace(result))
			throw Invalid($"Field '{path}' must be a non-empty string.");
		if (allowEmpty && (result!.IndexOf('\r') >= 0 || result.IndexOf('\n') >= 0))
			throw Invalid($"Field '{path}' cannot contain line breaks.");
		Token(result!, $"Field '{path}'");
		return result!;
	}

	private static bool Boolean(JsonElement parent, string name, string path)
	{
		if (!parent.TryGetProperty(name, out JsonElement value))
			return false;
		if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
			throw Invalid($"{Pascal($"field '{path}.{name}'")} must be a JSON boolean, but found {KindName(value.ValueKind)}.");
		return value.GetBoolean();
	}

	private static void Identifier(string value, string subject)
	{
		if (string.IsNullOrWhiteSpace(value) || !IdentifierChar(value[0], first: true) || value.Skip(1).Any(static c => !IdentifierChar(c, first: false)) || Keywords.Contains(value))
			throw Invalid($"{subject} must be a valid, non-keyword C# identifier, but found '{value}'.");
	}

	private static bool IdentifierChar(char value, bool first)
		=> value == '_' || char.GetUnicodeCategory(value) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber ||
			!first && char.GetUnicodeCategory(value) is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.NonSpacingMark or UnicodeCategory.Format;

	private static void Token(string value, string subject)
	{
		if (value.Any(static c => char.IsControl(c) || c is '\u2028' or '\u2029'))
			throw Invalid($"{subject} cannot contain control characters or Unicode line separators.");
	}

	private static bool ValidVersion(string value)
	{
		string[] parts = value.StartsWith("version=", StringComparison.Ordinal) ? value.Substring(8).Split('.') : [];
		return parts.Length is 1 or 2 && parts.All(static part => part.Length > 0 && part.All(static c => c is >= '0' and <= '9') && int.TryParse(part, out _));
	}

	private static string KindName(JsonValueKind kind)
		=> kind is JsonValueKind.True or JsonValueKind.False
			? "boolean"
			: kind == JsonValueKind.Undefined ? "undefined value" : kind.ToString().ToLowerInvariant();

	private static string Pascal(string value) => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value.Substring(1);

	private static string Escape(string value, bool xml)
		=> xml ? value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;") : value.Replace("\\", "\\\\").Replace("\"", "\\\"");

	private static InvalidDataException Invalid(string message) => new(message);

	private static StringBuilder File(string ns, string? usingDirective = null, bool nullable = false)
	{
		StringBuilder builder = new StringBuilder().AppendLine("// <auto-generated/>");
		if (nullable)
			builder.AppendLine("#nullable enable");
		builder.AppendLine("// Generated from project-data-schema.json by DataModelSchemaGenerator.").AppendLine();
		if (usingDirective is not null)
			builder.AppendLine(usingDirective).AppendLine();
		return builder.AppendLine($"namespace {ns};").AppendLine();
	}

	private static string ProjectProperties(Schema schema, string ns)
	{
		StringBuilder builder = File(ns);
		builder.AppendLine("internal static class ProjectProperties").AppendLine("{");
		foreach (PropertyDef property in schema.Required.Concat(schema.Optional))
		{
			builder.AppendLine($"\t/// <summary>{Escape(property.Description, xml: true)}</summary>");
			builder.AppendLine($"\tpublic const string {property.Name} = \"{property.Name}\";");
		}

		Array(builder, "Required", schema.Required.Select(static property => property.Name));
		Array(builder, "All", schema.Required.Concat(schema.Optional).Select(static property => property.Name));
		builder.AppendLine("}");
		return builder.ToString();
	}

	private static string ProjectItems(Schema schema, string ns)
	{
		StringBuilder builder = File(ns, "using System.Collections.Generic;");
		builder.AppendLine("internal static class ProjectItems").AppendLine("{");
		foreach (ItemDef item in schema.Items)
		{
			builder.AppendLine($"\t/// <summary>{Escape(item.Description, xml: true)}</summary>");
			if (item.Metadata.Count == 0)
				builder.AppendLine($"\tpublic const string {item.Name} = \"{item.Name}\";");
			else
			{
				builder.AppendLine($"\tpublic static class {item.Name}").AppendLine("\t{");
				builder.AppendLine($"\t\tpublic const string ItemType = \"{item.Name}\";");
				foreach (string metadata in item.Metadata)
					builder.AppendLine($"\t\tpublic const string {Pascal(metadata)} = \"{metadata}\";");
				builder.AppendLine("\t}");
			}
		}

		Array(builder, "AllItemTypes", schema.Items.Select(static item => item.Name));
		Array(builder, "RequiredItemTypes", schema.Items.Where(static item => item.Required).Select(static item => item.Name));
		Array(builder, "AllMetadata", schema.Items.SelectMany(static item => item.Metadata).Distinct(StringComparer.Ordinal));
		Map(builder, "MetadataByItemType", schema.Items.Where(static item => item.Metadata.Count > 0).Select(static item => (item.Name, (IEnumerable<string>)item.Metadata)));
		builder.AppendLine("}");
		return builder.ToString();
	}

	private static string TypedProperties(Schema schema, string ns)
	{
		StringBuilder builder = File(ns, "using System;", nullable: true);
		builder
			.AppendLine("internal readonly ref struct TypedProperties")
			.AppendLine("{")
			.AppendLine("\tprivate readonly KeyValueCollection inner;")
			.AppendLine("\tpublic TypedProperties(KeyValueCollection inner) => this.inner = inner;");
		foreach (PropertyDef property in schema.Required.Concat(schema.Optional))
		{
			builder.AppendLine($"\t/// <summary>{Escape(property.Description, xml: true)}</summary>");
			builder.AppendLine(schema.Required.Contains(property)
				? $"\tpublic string {property.Name} => this.inner[ProjectProperties.{property.Name}] ?? throw new InvalidOperationException(\"Required Data Model property '\" + ProjectProperties.{property.Name} + \"' is missing. The .lscache file may be incomplete or the property merge failed.\");"
				: $"\tpublic string? {property.Name} => this.inner[ProjectProperties.{property.Name}];");
		}

		builder
			.AppendLine("}")
			.AppendLine()
			.AppendLine("internal static class TypedPropertiesExtensions")
			.AppendLine("{")
			.AppendLine("\tpublic static TypedProperties Typed(this ProjectDataSnapshot snapshot) => new(snapshot.Properties);")
			.AppendLine("}");
		return builder.ToString();
	}

	private static string CacheFormat(Schema schema, string ns)
	{
		CacheFormatDef format = schema.Format;
		StringBuilder builder = File(ns, "using System.Collections.Generic;");
		builder.AppendLine("internal static class CacheFormat").AppendLine("{");
		builder.AppendLine($"\tpublic const string VersionHeader = \"{Escape(format.Version, xml: false)}\";");
		foreach (string field in FormatFields)
		{
			string value = format.Values[field];
			builder.AppendLine(field == "commentChar"
				? $"\tpublic const char {Pascal(field)} = '{(value is "'" ? "\\'" : value is "\\" ? "\\\\" : value)}';"
				: $"\tpublic const string {Pascal(field)} = \"{Escape(value, xml: false)}\";");
		}

		builder.AppendLine("\tpublic static class Sections").AppendLine("\t{");
		foreach (SectionDef section in format.Sections)
		{
			if (section.Description.Length > 0)
				builder.AppendLine($"\t\t/// <summary>{Escape(section.Description, xml: true)}</summary>");
			builder.AppendLine($"\t\tpublic const string {Pascal(section.Name)} = \"{Escape(section.Name, xml: false)}\";");
		}

		Array(builder, "All", format.Sections.Select(static section => section.Name), "\t\t");
		Map(builder, "MetadataBySection", format.Sections.Select(section => (section.Name, (IEnumerable<string>)(schema.Items.FirstOrDefault(item => item.Name == section.ItemType).Metadata ?? []))).Where(static entry => entry.Item2.Any()), "\t\t");
		builder.AppendLine("\t}").AppendLine().AppendLine("\tpublic static string SectionHeader(string name) => SectionOpen + name + SectionClose;").AppendLine("}");
		return builder.ToString();
	}

	private static string PathSentinels(List<(string Name, string Value)> sentinels, string ns)
	{
		StringBuilder builder = File(ns);
		builder.AppendLine("internal static class PathSentinels").AppendLine("{");
		foreach ((string name, string value) in sentinels)
			builder.AppendLine($"\tpublic const string {Pascal(name)} = \"{Escape(value, xml: false)}\";");
		builder.AppendLine("}");
		return builder.ToString();
	}

	private static void Array(StringBuilder builder, string name, IEnumerable<string> values, string indent = "\t") => builder.AppendLine($"{indent}public static readonly string[] {name} = [{string.Join(", ", values.Select(static value => $"\"{Escape(value, xml: false)}\""))}];");

	private static void Map(StringBuilder builder, string name, IEnumerable<(string, IEnumerable<string>)> entries, string indent = "\t")
	{
		builder.AppendLine($"{indent}public static readonly Dictionary<string, string[]> {name} = new(System.StringComparer.Ordinal)").AppendLine($"{indent}{{");
		foreach ((string key, IEnumerable<string> values) in entries)
			builder.AppendLine($"{indent}\t[\"{Escape(key, xml: false)}\"] = [{string.Join(", ", values.Select(static value => $"\"{Escape(value, xml: false)}\""))}],");
		builder.AppendLine($"{indent}}};");
	}

	private sealed record CacheFormatDef(string Version, Dictionary<string, string> Values, List<SectionDef> Sections);

	private sealed record Schema(List<PropertyDef> Required, List<PropertyDef> Optional, List<ItemDef> Items, CacheFormatDef Format, List<(string Name, string Value)> Sentinels);

}
