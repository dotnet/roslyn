---
applyTo: "**"
excludeAgent: "coding-agent"
---

# Temporary PR CI coverage gaps

Helix is unavailable for PR CI, so `azure-pipelines.yml` disables the Windows Helix test jobs. Delete this file when those jobs run again.

PR CI currently runs these test jobs:

- `Test_Linux_Debug` and `Test_Linux_Debug_Spanish_Single_Machine` run the .NET (`--testFramework:core`) targets of all unit test projects on Linux.
- `Test_Windows_Desktop_Release_64_Single_Machine` runs the .NET Framework targets of the test projects that have no Linux-runnable target. Its `--include` filter in `azure-pipelines.yml` lists those projects.

PR CI does not run these tests:

- The .NET Framework targets of test projects that also have a .NET target. This includes most compiler, workspaces, and C# IDE tests.
- Any test on Windows with .NET (CoreCLR).
- Tests in Debug configuration on Windows, or for x86.
- The compiler test variants for IOperation, runtime async, and used assemblies (`--testKind:ioperation`, `--testKind:runtimeasync`, and `--testKind:usedassemblies`).

## Review guidance

When a PR changes code or tests whose behavior depends on any of the following, leave a comment. Name the affected tests and say that PR CI does not run them. Ask the author to run them locally on Windows before merging.

- Tests marked with `WindowsOnly`, `WindowsDesktopOnly`, or `DesktopOnly` execution conditions, or with other conditions that skip them on Linux or .NET.
- Code under `#if NETFRAMEWORK` or `#if NET472`, or code that checks the OS or runtime at run time.
- Windows path handling, such as drive letters, backslash separators, UNC paths, or case-insensitive file names.
- Line-ending handling, such as CRLF.
- 32-bit or x86 behavior.
- Desktop-only features, such as `AppDomain`, assembly loading on .NET Framework, COM, or WinRT.
- IOperation trees, runtime async, or used-assembly tracking in the compiler.
