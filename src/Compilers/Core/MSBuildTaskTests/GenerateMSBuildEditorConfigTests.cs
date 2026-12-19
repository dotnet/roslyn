// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.BuildTasks.UnitTests
{
    public class GenerateMSBuildEditorConfigTests
    {
        [Fact]
        public void GlobalPropertyIsGeneratedIfEmpty()
        {
            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig();
            configTask.Execute();

            var result = configTask.ConfigFileContents;
            Assert.Equal(@"is_global = true
", result);
        }

        [Fact]
        public void PropertiesAreGeneratedInGlobalSection()
        {
            ITaskItem property1 = MSBuildUtil.CreateTaskItem("Property1", new Dictionary<string, string> { { "Value", "abc123" } });
            ITaskItem property2 = MSBuildUtil.CreateTaskItem("Property2", new Dictionary<string, string> { { "Value", "def456" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                PropertyItems = new[] { property1, property2 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true
build_property.Property1 = abc123
build_property.Property2 = def456
", result);
        }

        [Fact]
        public void ItemMetaDataCreatesSection()
        {
            ITaskItem item1 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true

[c:/file1.cs]
build_metadata.Compile.ToRetrieve = abc123
", result);
        }

        [Fact]
        public void MultipleItemMetaDataCreatesSections()
        {
            ITaskItem item1 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });
            ITaskItem item2 = MSBuildUtil.CreateTaskItem("c:/file2.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "def456" } });
            ITaskItem item3 = MSBuildUtil.CreateTaskItem("c:/file3.cs", new Dictionary<string, string> { { "ItemType", "AdditionalFiles" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "ghi789" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1, item2, item3 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true

[c:/file1.cs]
build_metadata.Compile.ToRetrieve = abc123

[c:/file2.cs]
build_metadata.Compile.ToRetrieve = def456

[c:/file3.cs]
build_metadata.AdditionalFiles.ToRetrieve = ghi789
", result);
        }

        [Fact]
        [WorkItem(52469, "https://github.com/dotnet/roslyn/issues/52469")]
        public void MultipleSpecialCharacterItemMetaDataCreatesSections()
        {
            ITaskItem item1 = MSBuildUtil.CreateTaskItem("c:/{f*i?le1}.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });
            ITaskItem item2 = MSBuildUtil.CreateTaskItem("c:/f,ile#2.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "def456" } });
            ITaskItem item3 = MSBuildUtil.CreateTaskItem("c:/f;i!le[3].cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "ghi789" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1, item2, item3 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true

[c:/\{f\*i\?le1\}.cs]
build_metadata.Compile.ToRetrieve = abc123

[c:/f\,ile\#2.cs]
build_metadata.Compile.ToRetrieve = def456

[c:/f\;i\!le\[3\].cs]
build_metadata.Compile.ToRetrieve = ghi789
", result);
        }

        [Fact]
        public void DuplicateItemSpecsAreCombinedInSections()
        {
            ITaskItem item1 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });
            ITaskItem item2 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { { "ItemType", "AdditionalFile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "def456" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1, item2 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true

[c:/file1.cs]
build_metadata.Compile.ToRetrieve = abc123
build_metadata.AdditionalFile.ToRetrieve = def456
", result);
        }

        [Fact]
        public void ItemIsMissingRequestedMetadata()
        {
            ITaskItem item1 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true

[c:/file1.cs]
build_metadata.Compile.ToRetrieve = 
", result);
        }

        [Fact]
        public void ItemIsMissingRequiredMetadata()
        {
            ITaskItem item1 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { });
            ITaskItem item2 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { { "ItemType", "Compile" } });
            ITaskItem item3 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { { "MetadataName", "ToRetrieve" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1, item2, item3 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true

[c:/file1.cs]
", result);
        }

        [Fact]
        public void PropertiesAreGeneratedBeforeItems()
        {
            ITaskItem item1 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });
            ITaskItem item2 = MSBuildUtil.CreateTaskItem("c:/file2.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "def456" } });
            ITaskItem item3 = MSBuildUtil.CreateTaskItem("c:/file3.cs", new Dictionary<string, string> { { "ItemType", "AdditionalFiles" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "ghi789" } });
            ITaskItem item4 = MSBuildUtil.CreateTaskItem("c:/file1.cs", new Dictionary<string, string> { { "ItemType", "AdditionalFiles" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "jkl012" } });

            ITaskItem property1 = MSBuildUtil.CreateTaskItem("Property1", new Dictionary<string, string> { { "Value", "abc123" } });
            ITaskItem property2 = MSBuildUtil.CreateTaskItem("Property2", new Dictionary<string, string> { { "Value", "def456" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1, item2, item3, item4 },
                PropertyItems = new[] { property1, property2 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true
build_property.Property1 = abc123
build_property.Property2 = def456

[c:/file1.cs]
build_metadata.Compile.ToRetrieve = abc123
build_metadata.AdditionalFiles.ToRetrieve = jkl012

[c:/file2.cs]
build_metadata.Compile.ToRetrieve = def456

[c:/file3.cs]
build_metadata.AdditionalFiles.ToRetrieve = ghi789
", result);
        }

        [Fact]
        public void ItemIsNotFullyQualifiedPath()
        {
            TaskItem item1 = new TaskItem("file1.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });
            TaskItem item2 = new TaskItem("subDir\\file2.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });
            TaskItem item3 = new TaskItem("someDir\\otherDir\\thirdDir\\..\\file3.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1, item2, item3 }
            };
            configTask.Execute();
            var result = configTask.ConfigFileContents;

            // MSBuild will convert the above relative paths to absolute paths based on the current location.
            // We replicate that behavior here to test we get the expected full paths 
            string executingLocation = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)?.Replace('\\', '/') ?? string.Empty;
            string expectedPath1 = $"{executingLocation}/file1.cs";
            string expectedPath2 = $"{executingLocation}/subDir/file2.cs";
            string expectedPath3 = $"{executingLocation}/someDir/otherDir/file3.cs";

            Assert.Equal($@"is_global = true

[{expectedPath1}]
build_metadata.Compile.ToRetrieve = abc123

[{expectedPath2}]
build_metadata.Compile.ToRetrieve = abc123

[{expectedPath3}]
build_metadata.Compile.ToRetrieve = abc123
", result);
        }

        [Fact]
        public void ItemsWithDifferentRelativeButSameFullPathAreCombined()
        {
            TaskItem item1 = new TaskItem("file1.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });
            TaskItem item2 = new TaskItem("someDir\\..\\file1.cs", new Dictionary<string, string> { { "ItemType", "AdditionalFile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "def456" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1, item2 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            // MSBuild will convert the above relative paths to absolute paths based on the current location.
            // We replicate that behavior here to test we get the expected full paths 
            string executingLocation = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)?.Replace('\\', '/') ?? string.Empty;
            string expectedPath = $"{executingLocation}/file1.cs";

            Assert.Equal($@"is_global = true

[{expectedPath}]
build_metadata.Compile.ToRetrieve = abc123
build_metadata.AdditionalFile.ToRetrieve = def456
", result);
        }

        [Fact]
        [WorkItem(43970, "https://github.com/dotnet/roslyn/issues/43970")]
        public void PropertiesWithNewLines()
        {
            // Currently new lines transfer from MSBuild through to the resulting configuration
            // which can break downstream parsing. This tests tracks issue #43970 and should
            // be adjusted when we address that.

            string longPropertyValue = @"this is 
a 
property
with  
linebreaks
"" quotation "" marks
and 
property = looking
values
";

            TaskItem property1 = new TaskItem("Property1", new Dictionary<string, string> { { "Value", longPropertyValue } });
            TaskItem property2 = new TaskItem("Property2", new Dictionary<string, string> { { "Value", "def456" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                PropertyItems = new[] { property1, property2 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true
build_property.Property1 = this is 
a 
property
with  
linebreaks
"" quotation "" marks
and 
property = looking
values

build_property.Property2 = def456
", result);
        }

        [ConditionalFact(typeof(WindowsOnly))]
        public void ItemMetadataPathIsAdjustedOnWindows()
        {
            ITaskItem item1 = MSBuildUtil.CreateTaskItem("c:\\file1.cs", new Dictionary<string, string> { { "ItemType", "Compile" }, { "MetadataName", "ToRetrieve" }, { "ToRetrieve", "abc123" } });

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                MetadataItems = new[] { item1 }
            };
            configTask.Execute();

            var result = configTask.ConfigFileContents;

            Assert.Equal(@"is_global = true

[c:/file1.cs]
build_metadata.Compile.ToRetrieve = abc123
", result);
        }

        [Fact]
        public void ConfigFileCanBeWrittenToDisk()
        {
            ITaskItem property1 = MSBuildUtil.CreateTaskItem("Property1", new Dictionary<string, string> { { "Value", "abc123" } });
            ITaskItem property2 = MSBuildUtil.CreateTaskItem("Property2", new Dictionary<string, string> { { "Value", "def456" } });

            var fileName = Path.Combine(TempRoot.Root, "ConfigFileCanBeWrittenToDisk.GenerateMSBuildEditorConfig.editorconfig");

            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                PropertyItems = new[] { property1, property2 },
                FileName = new TaskItem(fileName)
            };
            configTask.Execute();

            var expectedContents = @"is_global = true
build_property.Property1 = abc123
build_property.Property2 = def456
";

            Assert.True(File.Exists(fileName));
            Assert.True(configTask.WriteMSBuildEditorConfig());
            Assert.Equal(expectedContents, File.ReadAllText(fileName));
        }

        [Fact]
        public void FileNameIsResolvedAgainstProjectDirectory()
        {
            string projectDirectory = Path.Combine(TempRoot.Root, nameof(FileNameIsResolvedAgainstProjectDirectory));
            Directory.CreateDirectory(projectDirectory);

            string relativeFileName = nameof(FileNameIsResolvedAgainstProjectDirectory) + ".editorconfig";
            string currentDirectoryTarget = Path.Combine(Directory.GetCurrentDirectory(), relativeFileName);
            File.Delete(currentDirectoryTarget);

            TaskEnvironment taskEnvironment = TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(projectDirectory);
            GenerateMSBuildEditorConfig configTask = new GenerateMSBuildEditorConfig()
            {
                TaskEnvironment = taskEnvironment,
                PropertyItems = new ITaskItem[]
                {
                    new TaskItem("Property1", new Dictionary<string, string> { { "Value", "abc123" } }),
                },
                FileName = new TaskItem(relativeFileName),
            };
            Assert.True(configTask.Execute());

            string projectDirectoryTarget = Path.Combine(taskEnvironment.ProjectDirectory.Value, relativeFileName);

            try
            {
                // The file must be written relative to the project directory, not the process current directory.
                Assert.True(File.Exists(projectDirectoryTarget));
                Assert.False(File.Exists(currentDirectoryTarget));
                Assert.Equal(configTask.ConfigFileContents, File.ReadAllText(projectDirectoryTarget));
            }
            finally
            {
                File.Delete(projectDirectoryTarget);
                File.Delete(currentDirectoryTarget);
            }
        }

        [Fact]
        [WorkItem("https://github.com/dotnet/roslyn/issues/86593")]
        public void RelativeSectionsAndConfigRelativePathOptionsRoundTrip()
        {
            using var temp = new TempRoot();
            var projectDir = temp.CreateDirectory();
            var objDir = projectDir.CreateDirectory("obj");
            var componentsDir = projectDir.CreateDirectory("Components");
            var resourcesDir = projectDir.CreateDirectory("Resources");
            var configPath = Path.Combine(objDir.Path, "test.GeneratedMSBuildEditorConfig.editorconfig");

            var counterFile = Path.Combine(componentsDir.Path, "Counter.razor");
            var specialFile = Path.Combine(componentsDir.Path, "{My#Comp}[1].razor");
            var generatedInObj = Path.Combine(objDir.Path, "Generated.cs");
            var manifestFile = Path.Combine(projectDir.Path, "app.manifest");
            var projectDirWithSlash = projectDir.Path + Path.DirectorySeparatorChar;
            var objDirWithSlash = objDir.Path + Path.DirectorySeparatorChar;
            var resourcesDirWithSlash = resourcesDir.Path + Path.DirectorySeparatorChar;

            var propertyItems = new ITaskItem[]
            {
                MSBuildUtil.CreateTaskItem("ProjectDir", new Dictionary<string, string>
                {
                    ["Value"] = projectDirWithSlash,
                    ["ConfigRelativePath"] = "true",
                }),
                MSBuildUtil.CreateTaskItem("MSBuildProjectDirectory", new Dictionary<string, string>
                {
                    ["Value"] = projectDir.Path,
                    ["ConfigRelativePath"] = "true",
                }),
                MSBuildUtil.CreateTaskItem("IntermediateOutputPath", new Dictionary<string, string>
                {
                    ["Value"] = objDirWithSlash,
                    ["ConfigRelativePath"] = "true",
                }),
                MSBuildUtil.CreateTaskItem("IntermediateOutputDirNoSlash", new Dictionary<string, string>
                {
                    ["Value"] = objDir.Path,
                    ["ConfigRelativePath"] = "true",
                }),
                MSBuildUtil.CreateTaskItem("ApplicationManifest", new Dictionary<string, string>
                {
                    ["Value"] = manifestFile,
                    ["ConfigRelativePath"] = "true",
                }),
                MSBuildUtil.CreateTaskItem("EmptyPath", new Dictionary<string, string>
                {
                    ["Value"] = string.Empty,
                    ["ConfigRelativePath"] = "true",
                }),
                MSBuildUtil.CreateTaskItem("RelativeManifest", new Dictionary<string, string>
                {
                    ["Value"] = "app.manifest",
                    ["ConfigRelativePath"] = "true",
                }),
                MSBuildUtil.CreateTaskItem("UnmarkedPath", new Dictionary<string, string>
                {
                    ["Value"] = projectDirWithSlash,
                }),
            };

            var metadataItems = new ITaskItem[]
            {
                new TaskItem(counterFile, new Dictionary<string, string>
                {
                    ["ItemType"] = "AdditionalFiles",
                    ["MetadataName"] = "TargetPath",
                    ["TargetPath"] = "Components/Counter.razor",
                }),
                new TaskItem(Path.Combine(componentsDir.Path, "sub", "..", "Counter.razor"), new Dictionary<string, string>
                {
                    ["ItemType"] = "AdditionalFiles",
                    ["MetadataName"] = "CustomDir",
                    ["CustomDir"] = resourcesDirWithSlash,
                    ["ConfigRelativePath"] = "true",
                }),
                new TaskItem(specialFile, new Dictionary<string, string>
                {
                    ["ItemType"] = "AdditionalFiles",
                    ["MetadataName"] = "CustomDir",
                    ["CustomDir"] = "Components/",
                    ["ConfigRelativePath"] = "true",
                }),
                new TaskItem(generatedInObj, new Dictionary<string, string>
                {
                    ["ItemType"] = "Compile",
                    ["MetadataName"] = "Custom",
                    ["Custom"] = "val",
                }),
            };

            var configTask = new GenerateMSBuildEditorConfig
            {
                PropertyItems = propertyItems,
                MetadataItems = metadataItems,
                FileName = new TaskItem(configPath),
            };
            Assert.True(configTask.Execute());

            Assert.Equal($"""
                is_global = true
                config_relative_path.build_property.ProjectDir = ../
                config_relative_path.build_property.MSBuildProjectDirectory = ..
                config_relative_path.build_property.IntermediateOutputPath = ./
                config_relative_path.build_property.IntermediateOutputDirNoSlash = .
                config_relative_path.build_property.ApplicationManifest = ../app.manifest
                build_property.EmptyPath ={" "}
                build_property.RelativeManifest = app.manifest
                build_property.UnmarkedPath = {projectDirWithSlash}

                [../Components/Counter.razor]
                build_metadata.AdditionalFiles.TargetPath = Components/Counter.razor
                config_relative_path.build_metadata.AdditionalFiles.CustomDir = ../Resources/

                [../Components/{"\\{My\\#Comp\\}\\[1\\]"}.razor]
                build_metadata.AdditionalFiles.CustomDir = Components/

                [Generated.cs]
                build_metadata.Compile.Custom = val

                """, configTask.ConfigFileContents);

            var parsed = AnalyzerConfig.Parse(configTask.ConfigFileContents, configPath);
            var set = AnalyzerConfigSet.Create(new[] { parsed }, out var diagnostics);
            Assert.Empty(diagnostics);

            var globalOptions = set.GlobalConfigOptions.AnalyzerOptions;
            Assert.Equal(projectDirWithSlash, globalOptions["build_property.projectdir"]);
            Assert.Equal(projectDir.Path, globalOptions["build_property.msbuildprojectdirectory"]);
            Assert.Equal(objDirWithSlash, globalOptions["build_property.intermediateoutputpath"]);
            Assert.Equal(objDir.Path, globalOptions["build_property.intermediateoutputdirnoslash"]);
            Assert.Equal(manifestFile, globalOptions["build_property.applicationmanifest"]);
            Assert.Equal(string.Empty, globalOptions["build_property.emptypath"]);
            Assert.Equal("app.manifest", globalOptions["build_property.relativemanifest"]);
            Assert.Equal(projectDirWithSlash, globalOptions["build_property.unmarkedpath"]);

            var counterOptions = set.GetOptionsForSourcePath(counterFile).AnalyzerOptions;
            Assert.Equal("Components/Counter.razor", counterOptions["build_metadata.additionalfiles.targetpath"]);
            Assert.Equal(resourcesDirWithSlash, counterOptions["build_metadata.additionalfiles.customdir"]);

            var specialOptions = set.GetOptionsForSourcePath(specialFile).AnalyzerOptions;
            Assert.Equal("Components/", specialOptions["build_metadata.additionalfiles.customdir"]);

            var generatedOptions = set.GetOptionsForSourcePath(generatedInObj).AnalyzerOptions;
            Assert.Equal("val", generatedOptions["build_metadata.compile.custom"]);
        }

        [Fact]
        [WorkItem("https://github.com/dotnet/roslyn/issues/86593")]
        public void UseRelativePathsFalseEmitsFullPaths()
        {
            using var temp = new TempRoot();
            var projectDir = temp.CreateDirectory();
            var objDir = projectDir.CreateDirectory("obj");
            var configPath = Path.Combine(objDir.Path, "test.GeneratedMSBuildEditorConfig.editorconfig");
            var sourceFile = Path.Combine(projectDir.Path, "File.cs");
            var projectDirWithSlash = projectDir.Path + Path.DirectorySeparatorChar;

            var configTask = new GenerateMSBuildEditorConfig
            {
                UseRelativePaths = false,
                FileName = new TaskItem(configPath),
                PropertyItems = new[]
                {
                    MSBuildUtil.CreateTaskItem("ProjectDir", new Dictionary<string, string>
                    {
                        ["Value"] = projectDirWithSlash,
                        ["ConfigRelativePath"] = "true",
                    }),
                },
                MetadataItems = new[]
                {
                    new TaskItem(sourceFile, new Dictionary<string, string>
                    {
                        ["ItemType"] = "AdditionalFiles",
                        ["MetadataName"] = "RelativeDir",
                        ["RelativeDir"] = projectDirWithSlash,
                        ["ConfigRelativePath"] = "true",
                    }),
                },
            };
            Assert.True(configTask.Execute());

            var expectedSection = sourceFile.Replace('\\', '/');
            Assert.Equal($"""
                is_global = true
                build_property.ProjectDir = {projectDirWithSlash}

                [{expectedSection}]
                build_metadata.AdditionalFiles.RelativeDir = {projectDirWithSlash}

                """, configTask.ConfigFileContents);
        }

        [Fact]
        [WorkItem("https://github.com/dotnet/roslyn/issues/86593")]
        public void DuplicatePropertyAndMetadataUseConfigRelativePathWhenAnyRegistrationOptsIn()
        {
            using var temp = new TempRoot();
            var projectDir = temp.CreateDirectory();
            var objDir = projectDir.CreateDirectory("obj");
            var configPath = Path.Combine(objDir.Path, "test.GeneratedMSBuildEditorConfig.editorconfig");
            var sourceFile = Path.Combine(projectDir.Path, "File.resx");
            var projectDirWithSlash = projectDir.Path + Path.DirectorySeparatorChar;

            var configTask = new GenerateMSBuildEditorConfig
            {
                FileName = new TaskItem(configPath),
                PropertyItems = new[]
                {
                    // Duplicate registration where one omits ConfigRelativePath: both emit config_relative_path.
                    MSBuildUtil.CreateTaskItem("ProjectDir", new Dictionary<string, string>
                    {
                        ["Value"] = projectDirWithSlash,
                        ["ConfigRelativePath"] = "true",
                    }),
                    MSBuildUtil.CreateTaskItem("ProjectDir", new Dictionary<string, string>
                    {
                        ["Value"] = projectDirWithSlash,
                    }),
                    MSBuildUtil.CreateTaskItem("MixedOptInDir", new Dictionary<string, string>
                    {
                        ["Value"] = projectDirWithSlash,
                        ["ConfigRelativePath"] = "true",
                    }),
                    MSBuildUtil.CreateTaskItem("MixedOptInDir", new Dictionary<string, string>
                    {
                        ["Value"] = projectDirWithSlash,
                        ["ConfigRelativePath"] = "false",
                    }),
                },
                MetadataItems = new[]
                {
                    new TaskItem(sourceFile, new Dictionary<string, string>
                    {
                        ["ItemType"] = "AdditionalFiles",
                        ["MetadataName"] = "RelativeDir",
                        ["RelativeDir"] = projectDirWithSlash,
                        ["ConfigRelativePath"] = "true",
                    }),
                    new TaskItem(sourceFile, new Dictionary<string, string>
                    {
                        ["ItemType"] = "AdditionalFiles",
                        ["MetadataName"] = "RelativeDir",
                        ["RelativeDir"] = projectDirWithSlash,
                    }),
                },
            };
            Assert.True(configTask.Execute());

            Assert.Equal($"""
                is_global = true
                config_relative_path.build_property.ProjectDir = ../
                config_relative_path.build_property.ProjectDir = ../
                config_relative_path.build_property.MixedOptInDir = ../
                config_relative_path.build_property.MixedOptInDir = ../

                [../File.resx]
                config_relative_path.build_metadata.AdditionalFiles.RelativeDir = ../
                config_relative_path.build_metadata.AdditionalFiles.RelativeDir = ../

                """, configTask.ConfigFileContents);
        }

        [ConditionalFact(typeof(WindowsOnly))]
        [WorkItem("https://github.com/dotnet/roslyn/issues/86593")]
        public void WindowsCrossDriveAndCasingBehavior()
        {
            using var temp = new TempRoot();
            var rootDir = temp.CreateDirectory();
            var repoDir = rootDir.CreateDirectory("repo");
            var objDir = repoDir.CreateDirectory("obj");
            var rawConfigPath = Path.Combine(objDir.Path, "test.GeneratedMSBuildEditorConfig.editorconfig");
            var lowerDriveConfigPath = char.ToLowerInvariant(rawConfigPath[0]) + rawConfigPath.Substring(1);
            var upperDriveRepoPath = char.ToUpperInvariant(repoDir.Path[0]) + repoDir.Path.Substring(1);
            var upperCaseRepoSegmentPath = Path.Combine(
                char.ToUpperInvariant(rootDir.Path[0]) + rootDir.Path.Substring(1),
                "Repo",
                "File2.cs");
            var otherDriveLetter = char.ToUpperInvariant(rawConfigPath[0]) == 'Z' ? 'Y' : 'Z';
            var otherDriveDir = $@"{otherDriveLetter}:\other\proj\";
            var otherDriveFile = $@"{otherDriveLetter}:\other\File3.cs";
            var file1 = Path.Combine(upperDriveRepoPath, "File1.cs");

            var configTask = new GenerateMSBuildEditorConfig
            {
                FileName = new TaskItem(lowerDriveConfigPath),
                PropertyItems = new[]
                {
                    MSBuildUtil.CreateTaskItem("SameDriveDifferentLetterCase", new Dictionary<string, string>
                    {
                        ["Value"] = upperDriveRepoPath + @"\",
                        ["ConfigRelativePath"] = "true",
                    }),
                    MSBuildUtil.CreateTaskItem("OtherDrive", new Dictionary<string, string>
                    {
                        ["Value"] = otherDriveDir,
                        ["ConfigRelativePath"] = "true",
                    }),
                },
                MetadataItems = new[]
                {
                    MSBuildUtil.CreateTaskItem(file1, new Dictionary<string, string>
                    {
                        ["ItemType"] = "Compile",
                        ["MetadataName"] = "Meta",
                        ["Meta"] = "v1",
                    }),
                    MSBuildUtil.CreateTaskItem(upperCaseRepoSegmentPath, new Dictionary<string, string>
                    {
                        ["ItemType"] = "Compile",
                        ["MetadataName"] = "Meta",
                        ["Meta"] = "v2",
                    }),
                    MSBuildUtil.CreateTaskItem(otherDriveFile, new Dictionary<string, string>
                    {
                        ["ItemType"] = "Compile",
                        ["MetadataName"] = "Meta",
                        ["Meta"] = "v3",
                    }),
                },
            };
            Assert.True(configTask.Execute());

            Assert.Equal($"""
                is_global = true
                config_relative_path.build_property.SameDriveDifferentLetterCase = ../
                build_property.OtherDrive = {otherDriveDir}

                [../File1.cs]
                build_metadata.Compile.Meta = v1

                [../../Repo/File2.cs]
                build_metadata.Compile.Meta = v2

                [{otherDriveLetter}:/other/File3.cs]
                build_metadata.Compile.Meta = v3

                """, configTask.ConfigFileContents);

            var parsed = AnalyzerConfig.Parse(configTask.ConfigFileContents, lowerDriveConfigPath);
            var set = AnalyzerConfigSet.Create(new[] { parsed }, out var diagnostics);
            Assert.Empty(diagnostics);
            Assert.Equal("v1", set.GetOptionsForSourcePath(file1).AnalyzerOptions["build_metadata.compile.meta"]);
            Assert.Equal("v2", set.GetOptionsForSourcePath(upperCaseRepoSegmentPath).AnalyzerOptions["build_metadata.compile.meta"]);
            Assert.Equal("v3", set.GetOptionsForSourcePath(otherDriveFile).AnalyzerOptions["build_metadata.compile.meta"]);
        }
    }
}
