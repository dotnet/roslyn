# Experimental SourceLink and VersionStamp spike

The branch-controlled `azure-pipelines-official.yml` builds an ordinary reference and a
marker-bearing Roslyn drop, stamps the latter with the pinned experimental
`Microsoft.CloudBuild.VersionStamp` package, compares their version and managed-code facts,
then signs and verifies the outputs. The pipeline uploads evidence only. It has no product
publishing, feed-push, BAR-promotion, or Visual Studio insertion steps.
After signing and version verification, it invokes Arcade's insertion-manifest generator
directly, without rebuilding or repackaging the products. Resolved `.vsmand` outputs are
invalidated because the SDK's incremental inputs omit the referenced VSIX bytes.
An independent check binds resolved and final component manifests to their actual VSIX
SHA-256 hashes and CRCs. VS SDK download-size fields remain producer estimates, not exact
final archive lengths. This metadata generation does not upload or insert anything.

The marker profile uses public signing so registration and VSIX generation can retain their
normal place in the build. Public signing keeps the signed-image flag but reserves an empty
signature slot, which the stamper can edit without invalidating a completed signature.
The profile requires qualification with the actual CI registration loader and full drop.
Strong-name verification and the stamper's completed-signature rejection remain unchanged.

`StampMarkerSpace=true` enables `eng/targets/VersionStampMarkers.targets`. Ordinary and
design-time builds are unchanged. The target captures each producer's real file and informational
versions under its `obj` directory and substitutes fixed-width markers for assembly attributes
and version resources. Assembly binding and NuGet package identities remain real.
Official compiler commit attributes use a separate revision marker. Producer captures identify
the exact output filenames requiring that edit, including managed command-line executables and
MSBuild task assemblies; their existing version operations are extended without selecting native
apphosts or satellite assemblies. The inventory verifies the restored hash and its preservation
through signing and compares it with the ordinary build. Developer commit attributes stay unchanged.
Signed marker-space projects reserve their strong-name slot with public signing; the official
signing phase seals the finalized bytes. Without marker mode, existing signing settings are unchanged.
Marker mode also regenerates SDK build/publish dependency files. The SDK's incremental inputs
do not track the referenced assemblies' file versions, so an otherwise up-to-date manifest can
retain ordinary-build values after marker compilation. Regeneration keeps the declared text
marker contract consistent instead of conditionally skipping missing markers.
Preserved dependency-file compilation context retains ordinary signing options even though
marker compilation uses public signing.

Published project references are materialized before VS SDK file-manifest generation.
The SDK inspects those assembly files to decide whether to include declared NGen settings;
running that inspection before publishing makes a cold ordinary build differ from a warm rebuild.
In VSSDK `17.14.2120`, `GenerateFileManifest` calls `AssemblyName.GetAssemblyName` for each
NGen-eligible file. A failed inspection returns false and suppresses its NGen metadata.
The interactive desktop host's output group supplies paths under its publish directory, which
need not exist until `PublishProjectReferencesForVsixCreation` runs. Scheduling that target
only before container creation is too late: file-manifest generation is an earlier dependency.
`BeforeTargets="GenerateFileManifest"` makes the published files available for inspection.
This preserves the declared NGen application, architecture, and priority in both cold and
warm builds; none of those settings are comparison exceptions.

The policies distinguish Roslyn, auto-versioned Roslyn components, Razor, Razor VSIX, and
EditorConfig components. Fixed numeric product versions are calculated using the producing
compiler's version parser, including its partial-parse behavior. Registration attributes that
embed product versions as compile-time constants remain real: VersionStamp v1 does not edit
those literal-field or type-level attribute surfaces. The SourceLink validation profile uses
revision placeholders in compiler inputs and finalizes Portable PDBs and matching PE references.
This remains a nonpublishing qualification experiment, not production cache enablement.
Registration `.pkgdef` files retain their real values and are not selected for stamping.
The inventory recognizes UTF-8 and BOM-marked UTF-16 text, so a surviving registration marker
still fails independent verification instead of being hidden by its encoding.
These spike captures require a fresh marker build. They are not a late-value source for a reused
compile; production integration must evaluate current identities independently of compilation.

After saving the reference under `artifacts/tmp/versionstamp`, CI removes only the generated
`artifacts/bin`, `artifacts/obj`, `artifacts/packages`, and `artifacts/VSSetup` directories.
The marker pass uses normal Build/Pack targets. A solution-wide Rebuild can clean BuildHost
outputs after a custom target has built them, leaving cached Build results for missing files.

The branch vendors a frozen package set under `eng/version-stamping/experimental-packages`.
`experimental-stack.json` records every package hash and source commit. The stamper combines
merged VSIX support with the local SourceLink finalizer; the producer packages come from
dotnet/sourcelink PR #1784. None of these experimental packages is published to a feed.
Initialization verifies each package and every extracted tool/producer file. Packaged MSBuild
assets are imported as an isolated toolset rather than added to product dependencies.
A .NET 10 runtime is required in addition to Roslyn's SDK.

`VersionStampSourceLinkValidation=true` selects the verified producer packages.
`StampMarkerSpace=true` additionally enables `SourceLinkGeneratePlaceholders`. Current revisions
are written to `*.sourcelink.revisions.json` outside the compiler inputs. Unsupported symbol
formats fail before compilation rather than leaving unfinalized provenance.

The stamping driver retains its version-only verification before SourceLink specialization.
It then moves the independently writable component closures into one graph, so external PDBs
can update PE copies across bin, NuGet, and VSIX outputs. A separate metadata-reader proof checks
exact SourceLink replacements, deterministic PDB identities/checksums, unchanged MVID/COFF/IL and
unrelated PDB metadata, and exact selected-pair coverage before output handoff. Signing and
installer-metadata finalization remain downstream.
Standalone Portable PDBs, including check-compile symbols left by source-only packaging projects,
receive the same SourceLink, deterministic identity, and unrelated-byte preservation checks.
They have a separate exact coverage count; a PDB referenced by any PE cannot use this path.
Mixed native/portable CodeView layouts retain the native record's directory fields and payload.
Available SourceLink configuration, replacement values, coverage, and reports are copied to the
evidence directory even when finalization fails; a retained report is not a successful proof.

Local reuse probes can pass `-PreserveCompilerOutputs`, `-WorkRoot`, and `-EvidenceRoot` to keep
neutral compiler outputs intact and isolate each finalization run. CI does not use this option:
the full experiment must exercise the publication handoff.

Run the host workflow from PowerShell after building the applicable artifacts:

```powershell
# Verify and materialize the vendored experimental packages.
pwsh eng\Initialize-VersionStampTool.ps1 -Configuration Release

# Snapshot an ordinary, unsigned reference before the marker rebuild.
pwsh eng\Finalize-VersionStampInstallerMetadata.ps1 -Stage Reference -Configuration Release `
  -OfficialBuildId $officialBuildId -VisualStudioDropName $visualStudioDropName
pwsh eng\Invoke-VersionStamp.ps1 -Mode Reference -Configuration Release

# Build and pack with StampMarkerSpace=true from clean product roots, without signing or publishing, then:
pwsh eng\Invoke-VersionStamp.ps1 -Mode Stamp -Configuration Release -RequireReadyToRun -FinalizeSourceLink
pwsh eng\Finalize-VersionStampInstallerMetadata.ps1 -Stage PreSign -Configuration Release `
  -OfficialBuildId $officialBuildId -VisualStudioDropName $visualStudioDropName
pwsh eng\Invoke-VersionStamp.ps1 -Mode Compare -Configuration Release

# After signing the stamped artifacts:
pwsh eng\Invoke-VersionStamp.ps1 -Mode VerifySigned -Configuration Release
pwsh eng\Finalize-VersionStampInstallerMetadata.ps1 -Configuration Release `
  -OfficialBuildId $officialBuildId -VisualStudioDropName $visualStudioDropName
pwsh eng\Invoke-VersionStamp.ps1 -Mode VerifyInstallers -Configuration Release
pwsh eng\Run-VersionStampCompilerSmoke.ps1 -Configuration Release
```

Use the same build ID and local drop identity as the build that produced the inputs.
Use a fresh build materialization for each run. The host refuses to reuse existing closure
directories. It copies `artifacts/bin`, `artifacts/packages`, and `artifacts/VSSetup` into
independently writable closures, applies the checked-in rules, and verifies every inventoried
marker surface before replacing the corresponding output directory entries. Replacement avoids
mutating marker-space `obj` files through hardlinks; processes mapping publication outputs must
be closed before the handoff.

Rules under `eng/version-stamping/rules` are explicit producer contracts, not runtime discovery.
The independent inventory traverses loose files and nested ZIP/NuGet/VSIX entries directly.
An unselected owned marker causes verification failure rather than a success-shaped skip.
Pre-sign checks preserve IL, assembly identity, MVID, debug data, PDB files, and unselected leaf
bytes. Post-sign checks allow PE/catalog signatures and NuGet signature entries while retaining
version and managed-code facts. Ordinary-versus-stamped comparison allows compilation-dependent
PE/PDB identity differences and archive representation differences; it does not assert
byte-for-byte equivalence between the two separate compilations.
For `.pkgdef` comparisons between separate builds, only valid settings-manifest `CacheTag`
generation timestamps are normalized. Other registration values and text encoding must agree;
the files remain byte-identical throughout stamping.
For `.vsextension/extension.json`, the pinned VS SDK generates fresh visibility-constraint
GUIDs on each serialization. Cross-build comparison substitutes command-scoped names for
those identifiers only after checking their format, uniqueness, and absence of other references
in the document. All expressions, terms, commands, services, and other values still compare.
Raw-byte preservation during stamping remains mandatory.
Inventories retain generated VS manifests, catalogs, relationships, insertion metadata, and
extension configuration text for diagnosing comparison failures. Installer hashes and sizes
are not excluded from comparison.
Inventory, stamp verification, and cross-build comparison validate declared internal VSIX
file hashes against the actual inventoried payloads. Missing targets and stale checksums fail
before output handoff. Stamp verification permits only the exact 64-byte checksum spans to
change in those manifests, with every declared checksum independently bound to current bytes.
Other bytes, including NGen settings, paths, identities, estimates, and formatting, remain
immutable. A checksum on a nested container requires raw container evidence and
is rejected when only recursive leaf evidence is available.
The pinned PR tool refreshes compiler SWIX `manifest.json` file checksums through its shared
reference graph. This must still be qualified on the full CI drop; top-level insertion-manifest
regeneration is a separate operation and does not repair embedded hashes.
Build `3107506` qualified the embedded repair across the complete drop: all 356 declared
internal hashes validate, including 267 refreshed fields across the compiler VSIXes.

## VSSetup comparison contract

This section defines the intended comparison rules. The implemented subset includes the
existing `.pkgdef` and extension-constraint checks, independently validated internal and
outer payload digests, exact archive entry/attribute sets, and the compiler SWIX profile's
local relationship graph. Inventories carry raw container hashes, CRC32 values, lengths,
and entry facts in adjacent `.containers.json` files.
Comparisons report individual JSON fields and accepted, validated representation differences.
The qualified producer profiles cover captured VSSDK size estimates and directory-allocation
inputs, plus SWIX automatically sized file packages. Missing evidence or unsupported modes
remain failures. The table below is the acceptance contract, not a claim that real signing
and the full spike have completed.

### Producer evidence in the experimental pipeline

The reference and marker builds capture their actual SDK/SWIX commands from the build binlogs.
The host reads binlogs with forward compatibility, because agent images can ship an MSBuild
that writes a newer binlog format than the host's pinned SDK; it skips unknown records and
logs how many it skipped. Only task command-line events are read.
SDK package commands are replayed in isolated scratch storage with the pinned producer and its
packaged schemas. A filesystem observer snapshots the archive before metadata embedding.
The desktop replay runs in a compiled executable host: large ZIP parts use domain-scoped
isolated storage, which requires identity evidence absent from the default PowerShell host.
The replay must bind every original payload's exact bytes and leave the original outputs
unchanged. The producer's serializer supplies the provisional size views. This is validation
evidence collection, not a build-graph split or a product-repair build.

Post-sign verification permits an appended PowerShell Authenticode block only when the
original script bytes match exactly, allowing at most one added line break before the block.
Windows signature verification must also report `Valid`, checking the script digest and
certificate trust. Changed script bodies, malformed signatures, and untrusted signers fail.
NuGet signature entries may be added or replaced, but an existing signature entry cannot disappear.

The two qualified native dependencies (`libgit2-a418d9d.dylib` and `libe_sqlite3.dylib`)
use a thin 64-bit Mach-O preservation profile. It binds every image byte except the terminal
code-signature allocation, its final load command, and independently checked link-edit sizes.
All code-directory page hashes and the detached CMS signature over the primary code directory
must verify. This checks native payload preservation and CMS integrity; Apple certificate
trust remains the signing service's responsibility. Other native changes remain failures.

Signed VSIX envelopes are checked by the desktop framework's OPC signature verifier.
Every payload part must be signed, and the signer certificate must pass Windows chain
validation. Only the verified signature-origin, XML-signature, and certificate graph may
add entries. Application relationships and content-type declarations remain unchanged;
the ordinary leaf checks still reject modified or newly added application payloads.
Raw signed-container hashes, entries, and signature evidence remain in the inventory.

The experimental signer is built in private scratch storage from pinned Arcade source plus
a hash-bound manifest-refresh patch. The patch validates input digests, replaces signed
children, then updates only their fixed-width checksum spans before container signing.
The standard `MicrosoftDotNetSignToolTaskAssembly` global property selects the complete
private task package without modifying the restored public tool or publishing a package.
Build, package, source, and task-activation evidence is retained with the comparison reports.

SWIX capture binds the producer-emitted authored file list to declared payload hashes and
multiplicities. Generated template parts are classified separately. Unsupported size
authoring, untracked indirection, missing source files, or ambiguous provenance fail.
Archive bindings follow raw hashes, including nested copies. The known Arcade insertion
conversion is accepted only after validating its exact XML transformation, XML checksum,
and preservation of all other payloads and declarations.

The host compiles a hash-bound experimental source snapshot of `VersionStamp.Onboarding`.
This is not a published release or a replacement for the separately pinned stamping package.
The host uses the build SDK's .NET 11 runtime to read its MSBuild event format; product and
stamping-tool target frameworks are unchanged.

Only validated size/allocation fields acquire cross-build exceptions. Unknown fields,
installation behavior, identities, NGen settings, paths, archive contents, hashes, and CRCs
remain protected. SWIX outer payload sizes are exact: finalized source catalogs are refreshed
from the current archive length before the SDK regenerates insertion metadata, both before
and after signing. SDK estimates are not replaced with raw lengths. Refreshing an outer
catalog never changes a finalized archive or its signature.

Signing has a separate inventory of finalized pre-sign inputs, captured only after strict
comparison passes. The original marker inventory remains the within-stamp preservation
baseline. This separates intentional metadata finalization from signing-time changes without
allowing signing to alter real versions, machine type, identity, IL, MVID, debug data, or
unrelated metadata.

The acceptance condition is the conjunction of two checks: equivalent installation behavior
between the ordinary and stamped builds, and valid metadata for each build's own payloads.
Successful semantic comparison cannot compensate for failed integrity validation.

### Scope and defaults

Recognize formats by their location, schema, and producer, not by the filename alone.
The profiles cover VSSDK `18.15.90` VSIX manifests/catalogs (first qualified on `17.14.2120`)
and SWIX insertion outputs produced through Arcade `11.0.0-beta.26514.2` and SWIX `1.1.286`.
Record actual producer identities
and binary fingerprints; a similarly named or unqualified producer is not covered.
An unknown format retains raw-byte comparison. An unknown changed field in a recognized
format fails; adding an exception requires a producer/consumer contract and negative controls.

Require the same physical artifact and recursive entry sets, with exact, case-sensitive paths.
Reject duplicate JSON properties, duplicate entry or package identities, missing targets, and
escaping paths before constructing lookup tables. Do not collapse `lib/a.dll` and `Lib/a.dll`.
JSON object-property order is not significant for cross-build comparison; array order remains
significant unless a particular format explicitly defines that collection as unordered.
Do not generally equate missing, null, empty, and default-valued properties.

### Field rules

| Surface | Cross-build equality | Required validation within each build |
| --- | --- | --- |
| Package and installation behavior | Preserve identities, final versions, architecture/language qualifiers, dependency ranges, prerequisites, assets, installation roots and relative targets, registration, services, commands, activation expressions, and every NGen setting. Also preserve unclassified fields. | Match identities and declarations between the VSIX manifest, catalog, companion JSON, and component manifest at their respective stages. Keep experimental/non-experimental package variants separate. |
| `manifest.json` `files[].sha256` | The hash value may differ only after the referenced file passes the applicable content comparison. Preserve the exact filename and whether a checksum is declared. | Bind every non-null SHA-256 to that exact entry's current bytes. A hash cannot be matched to a similarly named or same-hash file elsewhere. Preserve empty entries, and hash nested containers as raw archives rather than their concatenated leaves. |
| SDK-allocated `extensionDir` | Permit a different allocated directory name only for packages whose captured producer inputs request SDK allocation. Preserve the installation root and the package-relative layout. Explicit folders, including `CommonExtensions` paths, compare exactly. | Check the declared root and a single safe generated directory component. All occurrences for the same package variant must use the same allocation. Map references consistently to a package-scoped identity; do not replace arbitrary path strings or use a random-looking name as proof of allocation. |
| OPC `_rels/.rels` and `_rels/manifest.json.rels` | Compare the resolved relationship graph: owning part, relationship type, target mode, exact resolved target, and multiplicity. Locally generated relationship IDs may differ under this profile; package IDs and other GUIDs are not covered. | Require valid, unique IDs in each relationship document and existing internal targets in the same archive. Preserve external targets exactly. Any use of an ID from another part must resolve through the same mapping; do not drop an ID and leave an unchecked reference. |
| `.vsextension/extension.json` visibility identifiers | Use the existing command-scoped rule only. All command names, expressions, terms, placements, and service declarations remain equal. | Require valid, unique, otherwise-unreferenced generated IDs. A changed expression or reference to an ID fails rather than being normalized. |
| Resolved insertion `.vsmand` and final component `.vsman` payload hash/CRC | Values may differ only for the same payload identity whose content has independently passed comparison. Preserve payload filenames, URLs/relative URLs, package membership, and other fields. | Recompute SHA-256 and declared CRC32 from the actual payload at the validation stage. A valid ordinary-build hash is not evidence for the stamped build. Require final URLs to agree with the configured local drop identity; no broad URL or path stripping. |
| `payloads[].size` | Compare the type and derivation of the value, not an unqualified integer equality or an arbitrary tolerance. | Exact-length profiles require the actual raw payload length. The pinned SDK's estimated-download-size profiles require their producer-stage evidence and recipe, including inherited estimates in later manifests. A positive value alone is not validation. |
| `installSizes`, including `targetDrive` | Compare a validated per-producer footprint calculation for the same installation contents. Do not ignore the whole object. | Use the producer's documented file, metadata, and allocation accounting. Do not assume every producer sums uncompressed ZIP lengths or uses identical rounding. Values copied into catalogs and insertion manifests must agree with their source-stage value. |
| ZIP representation | Compression, entry ordering, and ZIP timestamps may differ only where they do not change installable content or required package structure. | Validate the archive/OPC structure, exact entry set, entry contents, and relevant attributes such as executable mode. Do not extend a representation exception to permissions or content. |

For estimated download sizes, the pinned VSSDK starts from the archive length before embedding
the generated manifests, adds a 4096-byte allowance, and adds serialized metadata lengths.
That value is not the final ZIP length and is not recomputed by the insertion payload-info
task. Capture the inputs at that producer stage and verify the recipe independently. The
SWIX file-package profile instead uses current raw archive length for download size and
captured authored source-file lengths for automatic installed footprint. Generated template
parts are not authored footprint inputs. These recipes are not interchangeable.
Explicitly authored install sizes and unexplained mismatches remain failures.

Generated directory allocation is also producer-specific. The pinned VSSDK uses
`Path.GetRandomFileName()` only when the installation folder is not specified and no directory
is supplied by the content manifest. Capture that decision for each package; inferring it
from the final string alone is insufficient.

### Validation stages

1. Validate ordinary packaged inputs and capture their producer facts before taking the
   reference snapshot. Include raw container hashes/lengths, entry lengths and relevant
   attributes, package identities, directory-allocation inputs, and size-calculation inputs.
2. Validate marker inputs, then perform stamping. The within-stamp verifier retains its
   stronger byte-preservation contract: selected version/revision surfaces and independently
   verified checksum spans may change; unrelated bytes must not. Cross-build allowances for
   random directories or relationship IDs do not authorize the stamper to change them.
3. Refresh outer insertion metadata from the stamped VSIXes before validating cross-build
   equivalence. Apply the same manifest-only finalization stage to the ordinary reference.
   Validate current payload hash/CRC bindings on both sides and compare installation behavior.
   Keep these refreshed inventories separate from the stamp-preservation snapshots.
4. Sign only after pre-sign equivalence and integrity pass. Revalidate embedded references
   after signing, regenerate outer insertion metadata again, and bind it to the signed bytes.
   Earlier hashes cannot establish final integrity. Failure of Arcade's signing path to keep
   embedded references correct is an integration failure, not a comparison exception.

No step compiles or rebuilds products to repair metadata. Manifest-only finalization must
preserve finalized payload bytes and may update only its declared derived fields; package
identities, dependencies, NGen settings, and installation behavior remain protected.
Generating a local drop URL or component manifest does not authorize uploading or VS insertion.

### Qualification required before enabling exceptions

The older retained leaf inventories are sufficient to validate the current 356 embedded leaf
checksums, but do not contain raw container evidence. New snapshots capture container lengths,
hashes, CRCs, and entry attributes, including empty and directory entries. Producer size inputs
and directory-allocation decisions are captured separately from the producer invocations.
Collect missing evidence rather than infer successful validation from a normalized hash.
The post-sign insertion checker validates current hashes, CRCs, and exact lengths for qualified
SWIX payloads. SDK estimates retain their independently validated source-stage recipes.
The real signing and post-sign phases have not yet run in the full spike.

Each rule needs a positive case from the real artifact/producer and deliberately changed
negative cases. Required negatives include a dependency/version change, installation-root or
relative-path change, NGen enablement/application/architecture/priority change, duplicate or
case-colliding identities, missing/escaping targets, stale file or container hashes, incorrect
CRC, inconsistent allocated directories, dangling relationship IDs, changed relationship type
or target, and incorrect or unsupported size derivation. Unknown-field changes must fail too.

Report every accepted difference with its format, package/entry, field, rule, and integrity
evidence. Every changed field must either satisfy an explicit rule or remain a reported failure.
Do not add global GUID/path/hash exclusions or per-run
marker-presence filtering to obtain a passing comparison.

Evidence is under `artifacts/log/Release/VersionStamp`, alongside the build, marker-rebuild,
and signing binlogs. CI requires at least one inventoried non-Windows PE carrying markers.
The small local machine-policy check only changes a PE's machine identifier; the full pipeline
must prove stamping of actual crossgen2-produced ReadyToRun outputs.
