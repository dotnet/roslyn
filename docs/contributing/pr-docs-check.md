# Documentation proposals for merged PRs

[PR docs check orchestrator](../../.github/workflows/pr-docs-check-orchestrator.yml)
polls for PRs merged into `main` and dispatches
[PR Documentation Check](../../.github/workflows/pr-docs-check.md).
Both use pinned assets from
[`dotnet/arcade-skills`](https://github.com/dotnet/arcade-skills/tree/66ff5af3284b44201c0771e77352f6fb0db81ab5/workflows/pr-docs-check):
the reusable orchestrator discovers work, and the imported worker owns
preparation, analysis, draft publication, and source notifications. Roslyn's
wrapper adds product-specific documentation guidance.

The worker proposes **draft** PRs in `dotnet/docs`, with branches hosted in
`dotnet/docs.Automation`. It can edit only `docs/**`. It neither reviews nor
merges PRs. Trusted post-processing mentions the human source PR author in a
managed section of the docs PR description; it does not assign people or request
reviews. Humans mark drafts ready, choose reviewers, review, and merge.

## Configuration

Before enabling the workflows, configure these Actions repository variables:

| Variable | Value |
|---|---|
| `PR_DOCS_SOURCE_REPO` | Exact repository running the workflow, such as `dotnet/roslyn` or a testing fork. |
| `PR_DOCS_MAIN_VERSION` | Product release-train version developed on `main`, as `major.0`, one major above the highest matching release branch. |
| `PR_DOCS_RELEASE_BRANCH_PATTERN` | Python regex identifying source release branches, with a named `version` group containing a `major.minor` version. |
| `PR_DOCS_ENABLED` | `true` only after repository, App, inference, and version-policy setup is complete. |

Repository identities are compile-time import inputs in the worker: owner
`dotnet`, destination `docs`, and fork `docs.Automation`. To change them, edit the
wrapper and recompile. Both repositories must be public, distinct, in the same
fork network, and owned by the configured owner. The destination branch is
`main`. Do not replace these import inputs with Actions variables: gh-aw rejects
those expressions where the shared prompt embeds repository identities.

Choose the version policy explicitly rather than accepting ASP.NET Core's
defaults. For an SDK-based release train, a pattern such as
`^release/(?P<version>[0-9]+\.0)\.[0-9]+xx$` recognizes branches such as
`release/11.0.1xx`. Verify the observed highest version and configure
`PR_DOCS_MAIN_VERSION` accordingly. The resolver fails when no release branches
match or the configured main version disagrees. This is release-train evidence,
not proof that an individual change ships in a particular C#, Visual Basic,
.NET, or Visual Studio version. The wrapper requires corroborating that
availability. No ASP.NET Core monikers or directory templates are configured.
Only main-branch PRs are analyzed; release branches are read to verify the
version policy, not processed as source PRs.

Configure one GitHub App installed on **both** documentation repositories:

| Secrets | App repository permissions |
|---|---|
| `PR_DOCS_APP_ID`, `PR_DOCS_APP_PRIVATE_KEY` | Contents: write, Issues: write, Pull requests: write. |

These are the permissions requested by the shared worker's native publishing
token; they apply to both repositories. The App does not need an installation
on Roslyn. Also configure `COPILOT_GITHUB_TOKEN` for inference. The agent's
GitHub tools use Roslyn's read-only job token, not the publishing token.

The orchestrator uses only `GITHUB_TOKEN`, with Actions: write for dispatch and
Contents, Issues, and Pull requests: read for discovery. The worker's source
notification job has Issues and Pull requests: write for managing outcome
comments. Other worker job tokens cannot write source repository contents or
PR metadata: the local compilation guard removes gh-aw's inferred publishing
grants from `safe_outputs` and `conclusion` and disables optional shared-token
fallbacks. App tokens retain the permissions required by the shared worker.

## Operation and recovery

Deploy both workflow sources, the generated worker `.lock.yml`, and the cached
import under `.github/aw/imports/` to `main`. Both workflows require the configured
source repository, `PR_DOCS_ENABLED == 'true'`, and a `main`-branch run.
The orchestrator polls at minutes 17 and 47 each hour. It looks back seven days,
dispatches at most ten workers per run, and stops after two unsuccessful attempts
without an accepted outcome. In-flight runs, successful runs, and outcome
comments posted by `github-actions[bot]` with `<!-- roslyn-pr-docs-check -->`
prevent automatic redispatch.

Dispatch **PR docs check orchestrator** with `dry_run: true` to inspect decisions
without starting workers. Use `pr_numbers` to retry specific PRs regardless of
prior outcomes; in-flight runs are still skipped. Raise `lookback_hours` above
168 to catch up after a longer outage.

Alternatively, dispatch **PR Documentation Check** directly from `main` with
`pr_number`. `existing_draft: skip` is the default, including for orchestrator
dispatches. `refresh` permits the shared worker to update a matching, open,
bot-owned draft or report that it already contains sufficient documentation.
Closed PRs and human-controlled or ready-for-review PRs are not refresh targets.
The worker independently verifies the source PR and docs PR identities.

Docs branches use `docs/roslyn-pr-<number>` with optional shared-worker suffixes.
The shared worker reports drafted, skipped, drafting-failed, or restricted
outcomes; changes excluded by its security-concern gate receive only a generic
notification. Failed or missing publication is not reported as a successful
docs proposal. Review the workflow run and source comment before retrying.

Keep the worker's `run-name` ending in `#<pr_number>`, `bots: [github-actions]`,
and its `marker-id` aligned with the orchestrator. gh-aw supplies the
`aw_context` dispatch input.

## Updating and validating

Keep the import `@ref`, `helpers-ref`, and orchestrator `uses:` pinned to the same
arcade-skills commit. gh-aw caches the imported component automatically under
`.github/aw/imports/`; do not hand-edit that cache or the generated lock.
Shared helper implementations and their Python/Node tests are maintained in
arcade-skills, not copied into Roslyn's helper directory.

This pinned shared component requires **gh-aw v0.92.0**, matching its upstream
compile fixture. v1.4.8 rejects its nested secret-name expressions. Download the
appropriate standalone executable from the
[v0.92.0 release](https://github.com/github/gh-aw/releases/tag/v0.92.0);
the Windows amd64 asset has SHA-256
`4b487bf7e62a4e3b3cc843dad9e6a4fea3dbd19ab897660b044b2342a2dba9ed`.
Using the standalone binary leaves the installed gh-aw extension unchanged.

From the repository root, compile through the guard, then run its focused tests:

```powershell
Push-Location .github\workflows\pr-docs-check
dotnet run --file compile.cs -- C:\tools\gh-aw-v0.92.0.exe
dotnet run --file tests.cs
Pop-Location
```

The guard and its tests are .NET 11 file-based apps, isolated from Roslyn's
Arcade build by their local `global.json` and `Directory.Build.props`. The guard
rejects an unsupported compiler or unexpected job/permission layout and restores
the prior lock on failure. It also removes a publisher-only token reference
copied into the agent's schema configuration by this compiler. Do not use bare
`gh aw compile`: it does not apply the source-token restrictions. Reassess the
guard when updating the shared assets or compiler.

Commit the generated lock, import cache, and action-pin updates with the source
changes. Local compilation does not configure Apps or repository variables and
does not dispatch remote workflows. Before relying on the schedule, validate a
merged PR manually and inspect the orchestrator's dry-run report.
