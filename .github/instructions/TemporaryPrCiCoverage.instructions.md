---
applyTo: "**"
excludeAgent: "coding-agent"
---

# Temporary PR CI coverage gaps

Helix is unavailable for PR CI, so `azure-pipelines.yml` disables the Windows Helix test jobs. Delete this file when those jobs run again.

PR CI currently runs these test jobs:

- `Test_Linux_Debug` and `Test_Linux_Debug_Spanish_Single_Machine` run the .NET (`--testFramework:core`) targets of all unit test projects on Linux.
- `Test_Windows_Desktop_Release_64_Single_Machine` runs the .NET Framework (`net472`) targets of the unit test projects that its `--include` filter in `azure-pipelines.yml` selects.

PR CI does not run these tests:

- The .NET Framework targets of unit test projects that the `--include` filter does not select. This includes most compiler and workspaces tests.
- Any test on Windows with .NET (CoreCLR), including `-windows` targets of projects the filter does not select.
- Tests in Debug configuration on Windows, or for x86.

## Review guidance

When a PR changes code or tests whose behavior depends on any of the following, first find the affected tests and their test projects. Check each test's target framework, OS, and configuration against the jobs listed above. Leave a comment only for tests that no listed job runs. In the comment, name those tests, say that PR CI does not run them, and ask the author to run them locally on Windows before merging.

- Tests marked with `WindowsOnly`, `WindowsDesktopOnly`, or `DesktopOnly` execution conditions, or with other conditions that skip them on Linux or .NET.
- Tests that call `CompileAndVerify` or one of its variants and pass `expectedOutput` or `expectedReturnCode` only on Windows or .NET Framework, for example `expectedOutput: ExecutionConditionUtil.IsWindows ? "..." : null`. On Linux these tests compile the code but do not run it.
- Code under `#if NETFRAMEWORK` or `#if NET472`, or code that checks the OS or runtime at run time.
- Windows path handling, such as drive letters, backslash separators, UNC paths, or case-insensitive file names.
- Line-ending handling, such as CRLF.
- 32-bit or x86 behavior.
