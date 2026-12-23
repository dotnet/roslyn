// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis.CommandLine;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.BuildTasks
{
    /// <summary>
    /// Transforms a set of MSBuild Properties and Metadata into a global analyzer config.
    /// </summary>
    /// <remarks>
    /// This task takes a set of items passed in via <see cref="MetadataItems"/> and <see cref="PropertyItems"/> and transforms
    /// them into a global analyzer config. 
    /// 
    /// <see cref="PropertyItems"/> is expected to be a list of items whose <see cref="ITaskItem.ItemSpec"/> is the property name
    /// and have a metadata value called <c>Value</c> that contains the evaluated value of the property. Each of the ]
    /// <see cref="PropertyItems"/> will be transformed into an <c>build_property.<em>ItemSpec</em> = <em>Value</em></c> entry in the
    /// global section of the generated config file (or <c>config_relative_path.build_property.<em>ItemSpec</em></c> when
    /// <c>ConfigRelativePath="true"</c> is set and <see cref="UseRelativePaths"/> is enabled).
    /// 
    /// <see cref="MetadataItems"/> is expected to be a list of items whose <see cref="ITaskItem.ItemSpec"/> represents a file in the 
    /// compilation source tree. It should have two metadata values: <c>ItemType</c> is the name of the MSBuild item that originally 
    /// included the file (e.g. <c>Compile</c>, <c>AdditionalFile</c> etc.); <c>MetadataName</c> is expected to contain the name of
    /// another piece of metadata that should be retrieved and used as the output value in the file. It is expected that a given 
    /// file can have multiple entries in the <see cref="MetadataItems" /> differing by its <c>ItemType</c>.
    /// 
    /// Each of the <see cref="MetadataItems"/> will be transformed into a new section in the generated config file. The section
    /// header will be the path of the item relative to <see cref="FileName"/> when <see cref="UseRelativePaths"/> is enabled (falling
    /// back to the full path when a relative path cannot be formed), and each section will have a set of
    /// <c>build_metadata.<em>ItemType</em>.<em>MetadataName</em> = <em>RetrievedMetadataValue</em></c>, one per <c>ItemType</c>.
    /// 
    /// The Microsoft.Managed.Core.targets calls this task with the collected results of the <c>CompilerVisibleProperty</c> and
    /// <c>CompilerVisibleItemMetadata</c> item groups.
    /// </remarks>
    [MSBuildMultiThreadableTask]
    public sealed class GenerateMSBuildEditorConfig : Task, IMultiThreadableTask
    {
        private const string ConfigRelativePathMetadataName = "ConfigRelativePath";
        private static readonly char[] s_directorySeparators = ['\\', '/'];

        public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

        /// <remarks>
        /// Although this task does its own writing to disk, this
        /// output parameter is here for testing purposes.
        /// </remarks>
        [Output]
        public string ConfigFileContents { get; set; }

        [Required]
        public ITaskItem[] MetadataItems { get; set; }

        [Required]
        public ITaskItem[] PropertyItems { get; set; }

        public ITaskItem FileName { get; set; }

        public bool UseRelativePaths { get; set; }

        public GenerateMSBuildEditorConfig()
        {
            ConfigFileContents = string.Empty;
            MetadataItems = Array.Empty<ITaskItem>();
            PropertyItems = Array.Empty<ITaskItem>();
            FileName = new TaskItem();
            UseRelativePaths = true;
        }

        public override bool Execute()
        {
            string? configDirectory = TryGetConfigDirectory();
            HashSet<string>? propertyConfigRelative = configDirectory is not null
                ? CollectConfigRelativeKeys(PropertyItems, static item => item.ItemSpec)
                : null;
            HashSet<string>? metadataConfigRelative = configDirectory is not null
                ? CollectConfigRelativeKeys(MetadataItems, static item => GetMetadataOptionKey(item.GetMetadata("ItemType"), item.GetMetadata("MetadataName")))
                : null;

            StringBuilder builder = new StringBuilder();

            // we always generate global configs
            builder.AppendLine("is_global = true");

            // collect the properties into a global section
            foreach (var prop in PropertyItems)
            {
                string value = prop.GetMetadata("Value");
                if (configDirectory is not null &&
                    IsConfigRelative(propertyConfigRelative, prop.ItemSpec) &&
                    TryGetRelativePath(configDirectory, value, preserveTrailingSeparator: true, out string? relativeValue))
                {
                    builder.Append("config_relative_path.build_property.")
                           .Append(prop.ItemSpec)
                           .Append(" = ")
                           .AppendLine(relativeValue);
                }
                else
                {
                    builder.Append("build_property.")
                           .Append(prop.ItemSpec)
                           .Append(" = ")
                           .AppendLine(value);
                }
            }

            // group the metadata items by their resolved section header path
            var groupedItems = MetadataItems.GroupBy(i => GetSectionName(i, configDirectory));

            foreach (var group in groupedItems)
            {
                // write the section for this item
                builder.AppendLine()
                       .Append('[');
                EncodeString(builder, group.Key);
                builder.AppendLine("]");

                foreach (var item in group)
                {
                    string itemType = item.GetMetadata("ItemType");
                    string metadataName = item.GetMetadata("MetadataName");
                    if (!string.IsNullOrWhiteSpace(itemType) && !string.IsNullOrWhiteSpace(metadataName))
                    {
                        string value = item.GetMetadata(metadataName);
                        if (configDirectory is not null &&
                            IsConfigRelative(metadataConfigRelative, GetMetadataOptionKey(itemType, metadataName)) &&
                            TryGetRelativePath(configDirectory, value, preserveTrailingSeparator: true, out string? relativeValue))
                        {
                            builder.Append("config_relative_path.build_metadata.")
                                   .Append(itemType)
                                   .Append('.')
                                   .Append(metadataName)
                                   .Append(" = ")
                                   .AppendLine(relativeValue);
                        }
                        else
                        {
                            builder.Append("build_metadata.")
                                   .Append(itemType)
                                   .Append('.')
                                   .Append(metadataName)
                                   .Append(" = ")
                                   .AppendLine(value);
                        }
                    }
                }
            }

            ConfigFileContents = builder.ToString();
            return string.IsNullOrEmpty(FileName.ItemSpec) ? true : WriteMSBuildEditorConfig();
        }

        private string? TryGetConfigDirectory()
        {
            if (!UseRelativePaths || string.IsNullOrEmpty(FileName?.ItemSpec))
            {
                return null;
            }

            string fullPath = TaskEnvironment.GetFullPathNoThrow(FileName!.ItemSpec);
            if (!Path.IsPathFullyQualified(fullPath))
            {
                return null;
            }

            string? directory = Path.GetDirectoryName(fullPath);
            return string.IsNullOrEmpty(directory) ? null : directory;
        }

        private static HashSet<string>? CollectConfigRelativeKeys(ITaskItem[] items, Func<ITaskItem, string?> keySelector)
        {
            HashSet<string>? result = null;
            foreach (var item in items)
            {
                string rawMetadata = item.GetMetadata(ConfigRelativePathMetadataName);
                if (string.IsNullOrEmpty(rawMetadata))
                {
                    continue;
                }

                bool isConfigRelative = Utilities.TryConvertItemMetadataToBool(item, ConfigRelativePathMetadataName);
                string? key = keySelector(item);
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                if (!isConfigRelative)
                {
                    continue;
                }

                result ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                result.Add(key);
            }

            return result;
        }

        private static bool IsConfigRelative(HashSet<string>? keys, string? key)
            => keys is not null && !string.IsNullOrEmpty(key) && keys.Contains(key);

        private static string? GetMetadataOptionKey(string itemType, string metadataName)
            => string.IsNullOrWhiteSpace(itemType) || string.IsNullOrWhiteSpace(metadataName)
                ? null
                : $"{itemType}.{metadataName}";

        private static string GetSectionName(ITaskItem item, string? configDirectory)
        {
            string fullPath = item.GetMetadata("FullPath");
            if (configDirectory is not null &&
                TryGetRelativePath(configDirectory, fullPath, preserveTrailingSeparator: false, out string? relativePath))
            {
                return relativePath;
            }

            return NormalizeWithForwardSlash(fullPath);
        }

        // Path.GetRelativePath is unavailable on net472 and compares Windows paths case-insensitively.
        private static bool TryGetRelativePath(
            string configDirectory,
            string path,
            bool preserveTrailingSeparator,
            [NotNullWhen(returnValue: true)] out string? relativePath)
        {
            relativePath = null;

            if (!Path.IsPathFullyQualified(path))
            {
                return false;
            }

            bool hasTrailingSeparator = preserveTrailingSeparator && IsAnyDirectorySeparator(path[path.Length - 1]);

            string fullTargetPath;
            try
            {
#pragma warning disable RS0030 // Path.IsPathFullyQualified verified above; this call only canonicalizes it.
                fullTargetPath = Path.GetFullPath(path);
#pragma warning restore RS0030
            }
            catch (Exception ex) when (Utilities.IsIoRelatedException(ex))
            {
                return false;
            }

            string? configRoot = Path.GetPathRoot(configDirectory);
            string? targetRoot = Path.GetPathRoot(fullTargetPath);
            if (string.IsNullOrEmpty(configRoot) || string.IsNullOrEmpty(targetRoot) || !RootsEqual(configRoot, targetRoot))
            {
                return false;
            }

            string[] configSegments = SplitSegments(configDirectory, configRoot.Length);
            string[] targetSegments = SplitSegments(fullTargetPath, targetRoot.Length);

            // Global analyzer config section matching compares non-drive segments with StringComparison.Ordinal,
            // so only share prefix segments whose casing matches exactly.
            int commonCount = 0;
            int maxCommon = Math.Min(configSegments.Length, targetSegments.Length);
            while (commonCount < maxCommon && string.Equals(configSegments[commonCount], targetSegments[commonCount], StringComparison.Ordinal))
            {
                commonCount++;
            }

            int upCount = configSegments.Length - commonCount;
            int downCount = targetSegments.Length - commonCount;

            if (upCount == 0 && downCount == 0)
            {
                relativePath = hasTrailingSeparator ? "./" : ".";
                return true;
            }

            var builder = new StringBuilder();
            for (int i = 0; i < upCount; i++)
            {
                if (builder.Length > 0)
                {
                    builder.Append('/');
                }
                builder.Append("..");
            }

            for (int i = commonCount; i < targetSegments.Length; i++)
            {
                if (builder.Length > 0)
                {
                    builder.Append('/');
                }
                builder.Append(targetSegments[i]);
            }

            if (hasTrailingSeparator)
            {
                builder.Append('/');
            }

            relativePath = builder.ToString();
            return true;
        }

        private static bool IsAnyDirectorySeparator(char c)
            => c is '\\' or '/';

        private static bool RootsEqual(string root1, string root2)
        {
            string normalized1 = TrimTrailingSlashes(NormalizeWithForwardSlash(root1));
            string normalized2 = TrimTrailingSlashes(NormalizeWithForwardSlash(root2));

            if (!PlatformInformation.IsUnix)
            {
                if (normalized1.Length == 2 && normalized1[1] == ':' &&
                    normalized2.Length == 2 && normalized2[1] == ':')
                {
                    return char.ToUpperInvariant(normalized1[0]) == char.ToUpperInvariant(normalized2[0]);
                }

                if (normalized1.Length == 6 && normalized1.StartsWith("//?/", StringComparison.Ordinal) && normalized1[5] == ':' &&
                    normalized2.Length == 6 && normalized2.StartsWith("//?/", StringComparison.Ordinal) && normalized2[5] == ':')
                {
                    return char.ToUpperInvariant(normalized1[4]) == char.ToUpperInvariant(normalized2[4]);
                }
            }

            return string.Equals(normalized1, normalized2, StringComparison.Ordinal);
        }

        private static string TrimTrailingSlashes(string path)
        {
            int end = path.Length;
            while (end > 0 && path[end - 1] == '/')
            {
                end--;
            }

            return end == path.Length ? path : path.Substring(0, end);
        }

        private static string[] SplitSegments(string fullPath, int rootLength)
        {
            if (fullPath.Length <= rootLength)
            {
                return [];
            }

            return fullPath.Substring(rootLength).Split(s_directorySeparators, StringSplitOptions.RemoveEmptyEntries);
        }

        internal bool WriteMSBuildEditorConfig()
        {
            Debug.Assert(!string.IsNullOrEmpty(FileName.ItemSpec), "WriteMSBuildEditorConfig should only be called when FileName.ItemSpec is not null or empty.");

            try
            {
                var targetFileName = TaskEnvironment.GetAbsolutePath(FileName.ItemSpec);
                if (TaskEnvironment.FileExists(targetFileName))
                {
                    string existingContents = TaskEnvironment.FileReadAllText(targetFileName);
                    if (existingContents.Equals(ConfigFileContents))
                    {
                        return true;
                    }
                }
                var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                TaskEnvironment.FileWriteAllText(targetFileName, ConfigFileContents, encoding);
                return true;
            }
            catch (IOException ex)
            {
                Log.LogErrorFromException(ex);
                return false;
            }
        }

        /// <remarks>
        /// Filenames with special characters like '#' and'{' get written
        /// into the section names in the resulting .editorconfig file. Later,
        /// when the file is parsed in configuration options these special
        /// characters are interpretted as invalid values and ignored by the
        /// processor. We encode the special characters in these strings
        /// before writing them here.
        /// </remarks>

        private static void EncodeString(StringBuilder builder, string value)
        {
            foreach (var c in value)
            {
                if (c is '*' or '?' or '{' or ',' or ';' or '}' or '[' or ']' or '#' or '!')
                {
                    builder.Append('\\');
                }
                builder.Append(c);
            }
        }

        /// <remarks>
        /// Equivalent to Roslyn.Utilities.PathUtilities.NormalizeWithForwardSlash
        /// Both methods should be kept in sync.
        /// </remarks>
        private static string NormalizeWithForwardSlash(string p)
            => PlatformInformation.IsUnix ? p : p.Replace('\\', '/');
    }
}
