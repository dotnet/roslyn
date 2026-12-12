# Documentation proposals for merged PRs

[PR docs check orchestrator](../../.github/workflows/pr-docs-check-orchestrator.yml)
polls for PRs merged into `main` and dispatches the local
[PR Documentation Check](../../.github/workflows/pr-docs-check.md) worker to propose
user-facing documentation changes in a separate public repository. Polling and
dispatch use the pinned reusable workflow from
[`dotnet/arcade-skills`](https://github.com/dotnet/arcade-skills/blob/66ff5af3284b44201c0771e77352f6fb0db81ab5/.github/workflows/pr-docs-check-orchestrator.yml);
analysis, validation, and publication use Roslyn's .NET 11 helpers.
Neither workflow processes release branches or merges documentation PRs. The
agent has read-only GitHub access; publication runs in separate,
permission-controlled jobs.

The workflow is disabled until configured. Repository administrators must decide
the documentation destination, branch-hosting fork, and publishing GitHub Apps
before enabling it. For Microsoft Learn documentation, the usual destination
is `dotnet/docs`; use a maintained fork of that repository for branch hosting.
Both repositories must be public, distinct, and in the same fork network. The
head repository must be a fork, and the destination must have a `main` branch.
Direct-branch publication is not supported.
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
| `PR_DOCS_CSHARP_OWNER` | C# language documentation owner's GitHub login, without `@`; defaults to `billwagner`. |
| `PR_DOCS_ENABLED` | `true` after the remaining setup is complete. |

Use two separate GitHub Apps, installed only on their respective repositories.
App permissions are shared across an App's installations: do not install the
fork's content-writing App on the documentation destination. Set these Actions
secrets:

| Secrets | App installation and repository permissions |
|---|---|
| `PR_DOCS_APP_ID`, `PR_DOCS_APP_PRIVATE_KEY` | Documentation destination only; Contents: read for the native publisher's Git fetches; Pull requests: write for PR creation, human assignment, and review requests. |
| `PR_DOCS_FORK_APP_ID`, `PR_DOCS_FORK_APP_PRIVATE_KEY` | Documentation fork only; Contents: write, for commits and branches. |

Neither App needs an installation on Roslyn. The destination token used for
metadata requests has only Pull requests: write. Assignment on a PR accepts
that permission; destination Issues: write is not required.

The source notification job alone receives Issues: write on Roslyn's built-in
`GITHUB_TOKEN`, plus Contents: read for helper checkout and Pull requests: read
for source verification. It comments as `github-actions[bot]`. The orchestrator's
separate token has Actions: write to dispatch the worker and Contents, Issues,
and Pull requests: read to discover PRs and prior outcomes. It receives no App
secrets and cannot write repository contents or PR metadata. Other jobs'
built-in tokens cannot write repository data. The framework's activation and conclusion jobs
retain OIDC (`id-token: write`) for its telemetry and credit-accounting services;
that permission does not permit repository edits.

Also configure `COPILOT_GITHUB_TOKEN` for inference using the repository's existing
agentic-workflow authentication conventions. The agent never receives the
publishing App credentials. The docs PR author's displayed identity is determined
by the destination App.

## Operation and recovery

Deploy the orchestrator, Markdown worker, compiled `.lock.yml`, and helpers to
`main`. Both workflows require `PR_DOCS_ENABLED == 'true'`, the configured source
repository, and a `main`-branch run. The orchestrator runs twice an hour, at
minutes 17 and 47. It looks back seven days, dispatches at most ten workers per
run, and stops automatically retrying after two failed or cancelled attempts
that did not produce an outcome comment. The shared workflow handles paging,
in-flight deduplication, and prior-outcome checks; no polling implementation is
maintained here.

Dispatch **PR docs check orchestrator** with `dry_run: true` to inspect its
decisions without starting workers. Use `pr_numbers` to retry specific merged
PRs regardless of prior outcomes; in-flight runs are still skipped. Raise
`lookback_hours` above 168 to catch up after a longer outage. Alternatively,
dispatch **PR Documentation Check** directly from `main` with `pr_number`.
The worker revalidates the PR's merged state and `main` base through the API,
including PRs that originated in forks.

The worker accepts the shared orchestrator's `existing_draft` input only as
`skip`; it never refreshes existing docs PRs. gh-aw supplies the `aw_context`
dispatch input. Keep the worker's `run-name` ending in `#<pr_number>` and
`bots: [github-actions]`: the shared workflow parses that number and dispatches
with `GITHUB_TOKEN`.

The orchestrator recognizes `<!-- roslyn-pr-docs-check -->` in outcome comments
posted by `github-actions[bot]`. The worker also keeps its legacy
`<!-- pr-docs-check:notify-source-pr -->` marker so existing managed comments
are updated in place. The first poll can revisit PRs whose older comments lack
the new marker; the existing-proposal check still prevents duplicate docs PRs.
Any managed outcome, including a reported drafting failure, counts as handled;
retry explicitly after resolving a failure.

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
source author and assignees when they are human accounts. Ineligible assignees
generate warnings; they do not suppress the source notification. For each new
docs PR, trusted post-processing requests reviews from the human source PR
author and the configured C# docs owner. Duplicate logins are requested only
once, and the docs PR author is excluded because GitHub disallows self-review.
An ineligible reviewer generates a warning without preventing the other review
request. Reviewers must have access to the destination repository. Humans
perform reviews and merge; the workflow neither requests Copilot reviews nor
enables automatic merging.

To change the automation, use gh-aw v1.4.8, edit the Markdown and helpers, then run:

```powershell
Push-Location .github\workflows\pr-docs-check
dotnet run --file compile.cs
dotnet run --file tests.cs
Pop-Location
```

`compile.cs` wraps `gh aw compile pr-docs-check` and then enforces the workflow's
permission policy. An optional executable path selects a standalone gh-aw binary:
`dotnet run --file compile.cs -- C:\tools\gh-aw.exe`. Do not regenerate this
workflow with bare `gh aw compile`: v1.4.8 still infers source content/PR write
grants for native publication even when publishing uses separate App tokens.
The wrapper removes those grants from `safe_outputs` and `conclusion`, disables
optional shared-token/CI-trigger credential fallbacks, and rejects unexpected
jobs or permission grants. It restores the previous lock if compilation or
policy enforcement fails. The tests also reject a checked-in lock that bypasses
the policy. Reassess the policy when upgrading gh-aw.

The implementation and focused tests are .NET 11 C# file-based apps. Run them
from their directory so its `global.json` selects .NET 11 rather than Roslyn's
product SDK. The local `Directory.Build.props` isolates these apps from Roslyn's
Arcade build imports. Each helper job installs .NET 11 explicitly. `check.cs`
uses the pinned `System.CommandLine` package for its four subcommands; run
`dotnet run --file check.cs -- --help` for usage. Workflow inputs remain
environment variables, so credentials do not become command-line arguments.

Commit the generated lock alongside its source. No remote workflow dispatch,
App installation, or repository-variable changes are part of local validation.
The implementation is adapted from
[Aspire's documentation workflow](https://github.com/microsoft/aspire/blob/0ebf8dd80508b5413873161cef82a989807a162b/.github/workflows/pr-docs-check.md),
with Roslyn-specific signals and no release-branch routing.
