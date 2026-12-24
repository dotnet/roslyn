// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

if (args.Length != 4)
{
    throw new ArgumentException("Expected: values <obj-root> <values.json> <report.json>, inventory <closure> <values.json> <inventory.json>, verify <closure> <inventory.json> <report.json>, verify-installers <insertion-root> <manifest-list.json> <report.json>, apply <closure> <destination> <inventory.json>, compare <reference-inventory> <stamped-inventory> <report.json>, raw-diff <reference-root> <stamped-root> <report.json>, or recompute-identity <request.json> <work-dir> <report.json>.");
}

switch (args[0])
{
    case "producer-commands":
        ProducerCommands.Capture(args[1], args[2], args[3]);
        break;
    case "capture-swix":
        ProducerEvidence.CaptureSwix(args[1], args[2], args[3]);
        break;
    case "bind-producers":
        ProducerBindings.Bind(args[1], args[2], args[3]);
        break;
    case "refresh-exact-sizes":
        ExactPayloadSizes.Refresh(args[1], args[2], args[3]);
        break;
    case "values":
        CaptureValues(args[1], args[2], args[3]);
        break;
    case "inventory":
        ArtifactInventory.Create(args[1], args[2], args[3]);
        break;
    case "verify":
    case "verify-signed":
        ArtifactInventory.Verify(args[1], args[2], args[3], signed: args[0] == "verify-signed");
        break;
    case "apply":
        ArtifactInventory.Apply(args[1], args[2], args[3]);
        break;
    case "compare":
        ArtifactInventory.Compare(args[1], args[2], args[3]);
        break;
    case "raw-diff":
        RawDifferences.Report(args[1], args[2], args[3]);
        break;
    case "recompute-identity":
        IdentityRecompute.Run(args[1], args[2], args[3]);
        break;
    case "verify-installers":
        InstallerMetadata.Verify(args[1], args[2], args[3]);
        break;
    default:
        throw new ArgumentException($"Unknown command '{args[0]}'.");
}

static void CaptureValues(string objRoot, string valuesPath, string reportPath)
{
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    var compilerCommitAssemblies = new SortedSet<string>(StringComparer.Ordinal);
    var parsers = new Dictionary<string, (AssemblyLoadContext Context, MethodInfo Method)>(StringComparer.OrdinalIgnoreCase);
    string[] captures = Directory.GetFiles(objRoot, "versionstamp-real-values.json", SearchOption.AllDirectories);
    try
    {
        foreach (string path in captures.Order(StringComparer.Ordinal))
        {
            using var capture = JsonDocument.Parse(File.ReadAllText(path));
            string domain = capture.RootElement.GetProperty("domain").GetString()!;
            string informational = capture.RootElement.GetProperty("informationalVersion").GetString()!;
            string compiler = capture.RootElement.GetProperty("compilerAssembly").GetString()!;
            string commit = capture.RootElement.GetProperty("compilerCommitHash").GetString()!;
            if (commit.Length != 0)
            {
                if (commit.Length != 40 || !commit.All(char.IsAsciiHexDigit))
                {
                    throw new InvalidDataException($"Invalid compiler commit hash in {path}: '{commit}'.");
                }
                AddValue("CompilerCommitHash", commit, path);
                compilerCommitAssemblies.Add(capture.RootElement.GetProperty("targetFileName").GetString()!);
            }
            if (!parsers.TryGetValue(compiler, out var parser))
            {
                var context = new AssemblyLoadContext("producer-version-parser-" + parsers.Count, isCollectible: true);
                var assembly = context.LoadFromAssemblyPath(compiler);
                var type = assembly.GetType("Microsoft.CodeAnalysis.VersionHelper", throwOnError: true)!;
                var method = type.GetMethod("TryParse", BindingFlags.Static | BindingFlags.NonPublic,
                    binder: null, types: [typeof(string), typeof(Version).MakeByRefType()], modifiers: null)
                    ?? throw new MissingMethodException(type.FullName, "TryParse(string, out Version)");
                parser = (context, method);
                parsers.Add(compiler, parser);
            }

            object?[] arguments = [informational, null];
            // Resource emission uses the partial version even when the producer reports a failed parse.
            parser.Method.Invoke(null, arguments);
            string product = (arguments[1] as Version
                ?? throw new InvalidOperationException($"The producer returned no fixed product version for {path}.")).ToString();
            foreach (var (suffix, value) in new[]
            {
                ("FileVersion", capture.RootElement.GetProperty("fileVersion").GetString()!),
                ("InformationalVersion", informational),
                ("ProductVersion", product),
            })
            {
                string key = domain + suffix;
                AddValue(key, value, path);
            }
            // Builds record the markers they used; absent markers mean the default long ones.
            foreach (var (suffix, property) in new[] { ("FileVersionMarker", "fileVersionMarker"), ("InformationalVersionMarker", "informationalVersionMarker") })
            {
                if (capture.RootElement.TryGetProperty(property, out var marker) && marker.GetString() is { Length: > 0 } text)
                {
                    AddValue(domain + suffix, text, path);
                }
            }
        }
    }
    finally
    {
        foreach (var parser in parsers.Values)
        {
            parser.Context.Unload();
        }
    }
    if (values.Count == 0)
    {
        throw new InvalidOperationException("No producer version captures were found.");
    }
    ArtifactInventory.Write(valuesPath, values);
    ArtifactInventory.Write(reportPath, new { captures = captures.Length, values, producerCompilers = parsers.Keys, compilerCommitAssemblies });
    Console.WriteLine($"PRODUCER_VALUES captures={captures.Length} keys={values.Count}");

    void AddValue(string key, string value, string path)
    {
        if (values.TryGetValue(key, out string? existing) && existing != value)
        {
            throw new InvalidOperationException($"Producer policy '{key}' disagrees: '{existing}' versus '{value}' in {path}.");
        }
        values[key] = value;
    }
}
