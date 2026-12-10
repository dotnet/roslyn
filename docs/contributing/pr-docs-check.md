# Documentation proposals for merged PRs

[PR Documentation Check](../../.github/workflows/pr-docs-check.md) analyzes PRs
merged into `main` and proposes user-facing documentation changes in a separate
public repository. It does not process release branches or merge documentation
PRs. The agent has read-only GitHub access; publication runs in separate,
permission-controlled jobs.

The workflow is disabled until configured. Repository administrators must decide
the documentation destination, branch-hosting fork, and publishing GitHub App
before enabling it. For Microsoft Learn documentation, the usual destination
is `dotnet/docs`; use a maintained fork of that repository for branch hosting.
Both repositories must be public, in the same fork network, and the destination
must have a `main` branch. For direct branches, use the same owner/name for both.
The content policy allows changes only under `docs/` and `includes/`.

## Configuration

Set these Actions repository variables:

| Variable | Value |
|---|---|
| `PR_DOCS_SOURCE_REPO` | Exact repository running the workflow, such as `dotnet/roslyn` or a testing fork. |
| `PR_DOCS_TARGET_OWNER` | Documentation destination owner. |
| `PR_DOCS_TARGET_NAME` | Documentation destination repository name. |
| `PR_DOCS_HEAD_OWNER` | Owner of the documentation fork that receives branches. |
| `PR_DOCS_HEAD_NAME` | Name of that fork. |
| `PR_DOCS_ENABLED` | `true` after the remaining setup is complete. |

Set `PR_DOCS_APP_ID` and `PR_DOCS_APP_PRIVATE_KEY` as Actions secrets for the
publishing GitHub App. Install the same App on the source, destination, and fork,
including separate installations when owners differ. Grant:

| Repository | App repository permissions |
|---|---|
| Source Roslyn repository | Contents: read; Pull requests: read; Issues: write (source-PR comments). |
| Documentation destination | Contents: write; Pull requests: write; Issues: write (PR assignment). |
| Documentation fork | Contents: write; Pull requests: write (requested by the fork publication handler). |

Also configure `COPILOT_GITHUB_TOKEN` for inference using the repository's existing
agentic-workflow authentication conventions. The agent never receives the
publishing App credentials. The bot's displayed identity is determined by the
configured App, not a hard-coded login.

## Operation and recovery

After deploying both the Markdown workflow and its compiled `.lock.yml` to
`main`, dispatch **PR Documentation Check** from `main` with `pr_number` to
analyze an already merged PR. The workflow revalidates the PR's merged state and
base through the API. Fork-origin PR events may not have secrets available;
maintainers can use manual dispatch for those merged PRs.

The outcome is a ready-for-review docs PR, an evidence-based explanation that
no new PR is needed, or a failed run explaining why required docs could not be
prepared. The source PR receives an updated bot comment linking the real docs
PR or explaining the skip/failure. A missing PR is never reported as success.
Public API, syntax, diagnostic, compiler-option, and configuration changes
provide conservative signals; behavior changes without a signal still need
agent analysis.

Docs PRs use `docs/roslyn-pr-<number>` in the configured fork. Existing proposals,
including closed ones, are not recreated automatically. Review those proposals
before deciding whether to reopen or replace them. The workflow assigns the
source author and assignees when they are human accounts and requests an
approving (or substantive) source reviewer and Copilot. Ineligible assignees or
reviewers generate warnings; they do not suppress the source notification.

To change the automation, use gh-aw v1.4.5 or later, edit the Markdown and helpers,
then run:

```powershell
Push-Location .github\workflows\pr-docs-check
dotnet run --file tests.cs
Pop-Location
gh aw compile pr-docs-check
```

The implementation and focused tests are .NET 11 C# file-based apps. Run them
from their directory so its `global.json` selects .NET 11 rather than Roslyn's
product SDK. The local `Directory.Build.props` isolates these apps from Roslyn's
Arcade build imports. Each helper job installs .NET 11 explicitly. They use only
the BCL, with no external package dependencies.

Commit the generated lock alongside its source. No remote workflow dispatch,
App installation, or repository-variable changes are part of local validation.
The implementation is adapted from
[Aspire's documentation workflow](https://github.com/microsoft/aspire/blob/0ebf8dd80508b5413873161cef82a989807a162b/.github/workflows/pr-docs-check.md),
with Roslyn-specific signals and no release-branch routing.
