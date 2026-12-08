// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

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
	private static readonly (string Field, string Member)[] FormatMembers =
	[
		("hashHeaderPrefix", "HashHeaderPrefix"), ("sliceSeparator", "SliceSeparator"),
		("sectionOpen", "SectionOpen"), ("sectionClose", "SectionClose"), ("commentChar", "CommentChar"),
		("projectHeaderPrefix", "ProjectHeaderPrefix"), ("languagePrefix", "LanguagePrefix"),
		("primaryMarker", "PrimaryMarker"), ("lastDtbSucceededMarker", "LastDtbSucceededMarker"),
	];

	public void Initialize(IncrementalGeneratorInitializationContext context)
	{
		context.RegisterSourceOutput(context.AdditionalTextsProvider.Collect().Combine(context.CompilationProvider), static (output, input) =>
		{
			AdditionalText? file = null;
			foreach (AdditionalText candidate in input.Left)
			{
				if (!Path.GetFileName(candidate.Path).Equals(SchemaFileName, StringComparison.OrdinalIgnoreCase))
					continue;
				if (file is not null)
				{
					Report(output, candidate.Path, null, $"multiple additional files named '{SchemaFileName}' were provided.");
					return;
				}

				file = candidate;
			}

			if (file is null)
			{
				Report(output, SchemaFileName, null, "the required schema additional file was not provided.");
				return;
			}

			SourceText? text;
			try
			{
				text = file.GetText(output.CancellationToken);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Report(output, file.Path, null, $"the schema file could not be read: {ex.Message}");
				return;
			}

			if (text is null)
			{
				Report(output, file.Path, null, "the schema file could not be read.");
				return;
			}

			Schema schema;
			try
			{
				schema = Parse(text.ToString());
			}
			catch (JsonException ex)
			{
				Report(output, file.Path, text, $"the file does not contain valid JSON (line {ex.LineNumber.GetValueOrDefault() + 1}, byte {ex.BytePositionInLine.GetValueOrDefault() + 1}).");
				return;
			}
			catch (SchemaValidationException ex)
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

	private static void Add(SourceProductionContext context, string name, string source)
		=> context.AddSource(name, SourceText.From(source, Encoding.UTF8, SourceHashAlgorithm.Sha256));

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
		JsonElement itemsElement = Object(Required(root, "items", "items"), "'items'");
		List<ItemDef> items = Items(itemsElement);
		JsonElement formatElement = Object(Required(root, "cacheFormat", "cacheFormat"), "'cacheFormat'");
		CacheFormatDef format = Format(formatElement, new(items.Select(static item => item.Name), StringComparer.Ordinal));
		JsonElement sentinelsElement = Object(Required(root, "pathSentinels", "pathSentinels"), "'pathSentinels'");
		return new(required, optional, items, format, Sentinels(sentinelsElement));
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
			result.Add(new(name, Description(property, itemPath)));
		}

		return result;
	}

	private static List<ItemDef> Items(JsonElement element)
	{
		List<ItemDef> result = [];
		foreach (JsonProperty property in element.EnumerateObject())
		{
			string path = $"items.{property.Name}";
			Identifier(property.Name, "Item name");
			if (property.Name is "ProjectItems" or "AllItemTypes" or "RequiredItemTypes" or "AllMetadata" or "MetadataByItemType")
				throw Invalid($"Item name '{property.Name}' is reserved by the generated ProjectItems type.");
			JsonElement item = Object(property.Value, $"field '{path}'");
			result.Add(new(property.Name, Description(item, path), Boolean(item, "required", path), Metadata(item, path, property.Name)));
		}

		return result;
	}

	private static List<string> Metadata(JsonElement item, string path, string itemName)
	{
		if (!item.TryGetProperty("metadata", out JsonElement array))
			return [];
		Kind(array, JsonValueKind.Array, $"field '{path}.metadata'");
		List<string> result = [];
		var members = new HashSet<string>(StringComparer.Ordinal) { "ItemType", itemName };
		int index = 0;
		foreach (JsonElement value in array.EnumerateArray())
		{
			string itemPath = $"{path}.metadata[{index++}]";
			string name = String(value, itemPath);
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
		foreach ((string field, _) in FormatMembers)
			values.Add(field, String(element, field, "cacheFormat")!);
		if (values["commentChar"].Length != 1)
			throw Invalid("Field 'cacheFormat.commentChar' must contain exactly one character.");
		List<SectionDef> sections = [];
		var members = new HashSet<string>(StringComparer.Ordinal) { "Sections", "All", "MetadataBySection" };
		int index = 0;
		foreach (JsonElement value in Required(element, "sections", "cacheFormat.sections", JsonValueKind.Array).EnumerateArray())
		{
			string path = $"cacheFormat.sections[{index++}]";
			JsonElement section = Object(value, $"field '{path}'");
			string name = String(section, "name", path)!;
			string member = Pascal(name);
			Identifier(member, $"Field '{path}.name'");
			if (!members.Add(member))
				throw Invalid($"Field '{path}.name' produces duplicate generated member name '{member}'.");
			string? itemType = String(section, "itemType", path, optional: true);
			if (itemType is not null && !itemNames.Contains(itemType))
				throw Invalid($"Field '{path}.itemType' references unknown item type '{itemType}'.");
			sections.Add(new(name, Description(section, path), itemType));
		}

		return new(version, values, sections);
	}

	private static List<(string Name, string Value)> Sentinels(JsonElement element)
	{
		List<(string Name, string Value)> result = [];
		var names = new HashSet<string>(StringComparer.Ordinal) { "PathSentinels" };
		foreach (JsonProperty property in element.EnumerateObject())
		{
			if (property.Name.StartsWith("$", StringComparison.Ordinal))
				continue;
			string member = Pascal(property.Name);
			Identifier(member, "Path sentinel name");
			if (!names.Add(member))
				throw Invalid($"Path sentinel name '{property.Name}' produces duplicate generated member name '{member}'.");
			string value = String(property.Value, $"pathSentinels.{property.Name}");
			result.Add((property.Name, value));
		}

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
				throw Invalid($"{Upper(subject)} contains duplicate field '{property.Name}'.");
		return value;
	}

	private static JsonElement Kind(JsonElement value, JsonValueKind kind, string subject)
	{
		if (value.ValueKind != kind)
			throw Invalid($"{Upper(subject)} must be a JSON {KindName(kind)}, but found {KindName(value.ValueKind)}.");
		return value;
	}

	private static string? String(JsonElement parent, string name, string path, bool optional = false, bool identifier = false)
	{
		if (!parent.TryGetProperty(name, out JsonElement value))
		{
			if (optional)
				return null;
			throw Invalid($"Required field '{path}.{name}' is missing.");
		}

		string result = String(value, $"{path}.{name}");
		if (identifier)
			Identifier(result, $"Field '{path}.{name}'");
		return result;
	}

	private static string String(JsonElement value, string path)
	{
		Kind(value, JsonValueKind.String, $"field '{path}'");
		string? result = value.GetString();
		if (string.IsNullOrWhiteSpace(result))
			throw Invalid($"Field '{path}' must be a non-empty string.");
		Token(result!, $"Field '{path}'");
		return result!;
	}

	private static string Description(JsonElement parent, string path)
	{
		if (!parent.TryGetProperty("description", out JsonElement value))
			return "";
		Kind(value, JsonValueKind.String, $"field '{path}.description'");
		string result = value.GetString()!;
		Token(result, $"Field '{path}.description'");
		return result;
	}

	private static bool Boolean(JsonElement parent, string name, string path)
	{
		if (!parent.TryGetProperty(name, out JsonElement value))
			return false;
		if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
			throw Invalid($"{Upper($"field '{path}.{name}'")} must be a JSON boolean, but found {KindName(value.ValueKind)}.");
		return value.GetBoolean();
	}

	private static void Identifier(string value, string subject)
	{
		if (string.IsNullOrWhiteSpace(value) || !IdentifierStart(value[0]) || value.Skip(1).Any(static c => !IdentifierPart(c)) || Keywords.Contains(value))
			throw Invalid($"{subject} must be a valid, non-keyword C# identifier, but found '{value}'.");
	}

	private static bool IdentifierStart(char value)
		=> value == '_' || char.GetUnicodeCategory(value) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber;

	private static bool IdentifierPart(char value)
		=> IdentifierStart(value) || char.GetUnicodeCategory(value) is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.NonSpacingMark or UnicodeCategory.Format;

	private static void Token(string value, string subject)
	{
		if (value.Any(static c => char.IsControl(c) || c is '\u2028' or '\u2029'))
			throw Invalid($"{subject} cannot contain control characters or Unicode line separators.");
	}

	private static bool ValidVersion(string value)
	{
		string[] parts = value.StartsWith("version=", StringComparison.Ordinal) ? value.Substring(8).Split('.') : [];
		return parts.Length is 1 or 2 && parts.All(static part => part.Length > 0 && part.All(static c => c is >= '0' and <= '9') && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out _));
	}

	private static string KindName(JsonValueKind kind) => kind switch
	{
		JsonValueKind.Object => "object",
		JsonValueKind.Array => "array",
		JsonValueKind.String => "string",
		JsonValueKind.Number => "number",
		JsonValueKind.True or JsonValueKind.False => "boolean",
		JsonValueKind.Null => "null",
		JsonValueKind.Undefined => "undefined value",
		_ => kind.ToString(),
	};

	private static string Upper(string value) => char.ToUpperInvariant(value[0]) + value.Substring(1);

	private static string Pascal(string value) => value.Length == 0 ? value : Upper(value);

	private static string Xml(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

	private static string Literal(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");

	private static SchemaValidationException Invalid(string message) => new(message);

	private static StringBuilder File(string ns, string? usingDirective = null, bool nullable = false)
	{
		StringBuilder builder = new();
		builder.AppendLine("// <auto-generated/>");
		if (nullable)
			builder.AppendLine("#nullable enable");
		builder.AppendLine("// Generated from project-data-schema.json by DataModelSchemaGenerator.");
		builder.AppendLine();
		if (usingDirective is not null)
		{
			builder.AppendLine(usingDirective);
			builder.AppendLine();
		}

		builder.AppendLine($"namespace {ns};");
		builder.AppendLine();
		return builder;
	}

	private static string ProjectProperties(Schema schema, string ns)
	{
		StringBuilder builder = File(ns);
		Lines(builder, "internal static class ProjectProperties", "{");
		foreach (PropertyDef property in schema.Required.Concat(schema.Optional))
		{
			builder.AppendLine($"\t/// <summary>{Xml(property.Description)}</summary>");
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
		Lines(builder, "internal static class ProjectItems", "{");
		foreach (ItemDef item in schema.Items)
		{
			builder.AppendLine($"\t/// <summary>{Xml(item.Description)}</summary>");
			if (item.Metadata.Count == 0)
				builder.AppendLine($"\tpublic const string {item.Name} = \"{item.Name}\";");
			else
			{
				Lines(builder, $"\tpublic static class {item.Name}", "\t{");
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
		Lines(
			builder,
			"internal readonly ref struct TypedProperties",
			"{",
			"\tprivate readonly KeyValueCollection inner;",
			"\tpublic TypedProperties(KeyValueCollection inner) => this.inner = inner;");
		foreach (PropertyDef property in schema.Required.Concat(schema.Optional))
		{
			builder.AppendLine($"\t/// <summary>{Xml(property.Description)}</summary>");
			builder.AppendLine(schema.Required.Contains(property)
				? $"\tpublic string {property.Name} => this.inner[ProjectProperties.{property.Name}] ?? throw new InvalidOperationException(\"Required Data Model property '\" + ProjectProperties.{property.Name} + \"' is missing. The .lscache file may be incomplete or the property merge failed.\");"
				: $"\tpublic string? {property.Name} => this.inner[ProjectProperties.{property.Name}];");
		}

		Lines(
			builder,
			"}",
			"",
			"internal static class TypedPropertiesExtensions",
			"{",
			"\tpublic static TypedProperties Typed(this ProjectDataSnapshot snapshot) => new(snapshot.Properties);",
			"}");
		return builder.ToString();
	}

	private static string CacheFormat(Schema schema, string ns)
	{
		CacheFormatDef format = schema.Format;
		StringBuilder builder = File(ns, "using System.Collections.Generic;");
		Lines(builder, "internal static class CacheFormat", "{");
		builder.AppendLine($"\tpublic const string VersionHeader = \"{Literal(format.Version)}\";");
		foreach ((string field, string member) in FormatMembers)
		{
			string value = format.Values[field];
			builder.AppendLine(field == "commentChar"
				? $"\tpublic const char {member} = '{(value is "'" ? "\\'" : value is "\\" ? "\\\\" : value)}';"
				: $"\tpublic const string {member} = \"{Literal(value)}\";");
		}

		Lines(builder, "\tpublic static class Sections", "\t{");
		foreach (SectionDef section in format.Sections)
		{
			if (section.Description.Length > 0)
				builder.AppendLine($"\t\t/// <summary>{Xml(section.Description)}</summary>");
			builder.AppendLine($"\t\tpublic const string {Pascal(section.Name)} = \"{Literal(section.Name)}\";");
		}

		Array(builder, "All", format.Sections.Select(static section => section.Name), "\t\t");
		Map(builder, "MetadataBySection", format.Sections.Select(section => (section.Name, (IEnumerable<string>)(schema.Items.FirstOrDefault(item => item.Name == section.ItemType)?.Metadata ?? []))).Where(static entry => entry.Item2.Any()), "\t\t");
		Lines(builder, "\t}", "", "\tpublic static string SectionHeader(string name) => SectionOpen + name + SectionClose;", "}");
		return builder.ToString();
	}

	private static string PathSentinels(List<(string Name, string Value)> sentinels, string ns)
	{
		StringBuilder builder = File(ns);
		Lines(builder, "internal static class PathSentinels", "{");
		foreach ((string name, string value) in sentinels)
			builder.AppendLine($"\tpublic const string {Pascal(name)} = \"{Literal(value)}\";");
		builder.AppendLine("}");
		return builder.ToString();
	}

	private static void Array(StringBuilder builder, string name, IEnumerable<string> values, string indent = "\t")
		=> builder.AppendLine($"{indent}public static readonly string[] {name} = [{string.Join(", ", values.Select(static value => $"\"{Literal(value)}\""))}];");

	private static void Lines(StringBuilder builder, params string[] lines)
	{
		foreach (string line in lines)
			builder.AppendLine(line);
	}

	private static void Map(StringBuilder builder, string name, IEnumerable<(string, IEnumerable<string>)> entries, string indent = "\t")
	{
		Lines(builder, $"{indent}public static readonly Dictionary<string, string[]> {name} = new(System.StringComparer.Ordinal)", $"{indent}{{");
		foreach ((string key, IEnumerable<string> values) in entries)
			builder.AppendLine($"{indent}\t[\"{Literal(key)}\"] = [{string.Join(", ", values.Select(static value => $"\"{Literal(value)}\""))}],");
		builder.AppendLine($"{indent}}};");
	}

	private sealed record PropertyDef(string Name, string Description);

	private sealed record ItemDef(string Name, string Description, bool Required, List<string> Metadata);

	private sealed record SectionDef(string Name, string Description, string? ItemType);

	private sealed record CacheFormatDef(string Version, Dictionary<string, string> Values, List<SectionDef> Sections);

	private sealed record Schema(List<PropertyDef> Required, List<PropertyDef> Optional, List<ItemDef> Items, CacheFormatDef Format, List<(string Name, string Value)> Sentinels);

	private sealed class SchemaValidationException(string message) : Exception(message);
}
