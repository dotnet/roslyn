---
name: PR Documentation Check
run-name: "PR Documentation Check #${{ inputs.pr_number }}"
description: Analyze merged Roslyn PRs and propose fork-backed draft documentation updates.

on:
  workflow_dispatch:
    inputs:
      pr_number:
        description: "Merged main-branch PR number to analyze"
        required: true
        type: string
      existing_draft:
        description: "Skip an existing PR, or refresh an eligible bot-owned draft"
        required: true
        default: skip
        type: choice
        options: [skip, refresh]
  roles: [admin, maintainer, write]
  bots: [github-actions]
  reaction: none
  status-comment: false

# Setup: docs/contributing/pr-docs-check.md. Forks must opt in explicitly.
if: >-
  vars.PR_DOCS_ENABLED == 'true' &&
  github.repository == vars.PR_DOCS_SOURCE_REPO &&
  github.ref == 'refs/heads/main'

concurrency:
  group: pr-docs-check-${{ inputs.pr_number }}
  cancel-in-progress: false
  job-discriminator: ${{ github.run_id }}

strict: true
timeout-minutes: 30
max-turns: 60

permissions:
  contents: read
  issues: read
  pull-requests: read

engine: copilot
model: gpt-6.1-sol
env:
  COPILOT_PROVIDER_WIRE_API: responses

imports:
  # This component's nested secret inputs require its upstream-tested gh-aw v0.92.0 compiler.
  # Keep the import, helpers-ref, and orchestrator pins at the same commit.
  - uses: dotnet/arcade-skills/workflows/pr-docs-check/pr-docs-check.md@66ff5af3284b44201c0771e77352f6fb0db81ab5
    with:
      source-repository: "${{ github.repository }}"
      source-base-branch: main
      product-name: Roslyn
      docs-owner: dotnet
      docs-repository-name: docs
      docs-head-repository-name: docs.Automation
      docs-base-branch: main
      docs-content-root: docs
      docs-branch-prefix: docs/roslyn-pr-
      marker-id: roslyn-pr-docs-check
      docs-app-client-id-secret: PR_DOCS_APP_ID
      docs-app-private-key-secret: PR_DOCS_APP_PRIVATE_KEY
      main-version: "${{ vars.PR_DOCS_MAIN_VERSION }}"
      release-branch-pattern: "${{ vars.PR_DOCS_RELEASE_BRANCH_PATTERN }}"
      helpers-ref: "66ff5af3284b44201c0771e77352f6fb0db81ab5"
---

## Roslyn guidance

- Focus on user-facing C#, Visual Basic, and Roslyn SDK documentation under `docs/`.
  Distinguish language/compiler behavior from IDE-only features.
- Consider syntax and binding changes, public APIs (`PublicAPI.Shipped.txt` and
  `PublicAPI.Unshipped.txt`), compiler diagnostics and command-line options,
  analyzers, code style and `.editorconfig`, refactorings, scripting, and supported
  platforms. Inspect source changes even when the shared signals do not identify
  these Roslyn-specific surfaces.
- Treat changes to `Syntax.xml`, `BoundNodes.xml`, `ErrorCode.cs`,
  `IDEDiagnosticIds.cs`, option definitions, and user-facing resources as prompts
  to check the affected public documentation.
- Tests, build/CI, dependency maintenance, and internal refactoring alone do not
  establish a documentation need. Cite concrete evidence for a no-op.
- The resolved product version identifies the configured source release train;
  it does not by itself establish the C#, Visual Basic, .NET, or Visual Studio
  version in which an individual change ships. Corroborate availability from
  source and existing docs; surface uncertainty rather than inventing a version.
- Follow the destination's existing conceptual, migration, and breaking-change
  conventions. Do not copy ASP.NET Core monikers or directory layouts into Roslyn
  documentation.
