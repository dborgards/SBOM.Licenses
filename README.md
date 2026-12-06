# SBOM.Licenses

Export license evidence for NuGet dependencies listed in **CycloneDX JSON** or **SPDX 2.x JSON**. The output contains license/notice files and a machine-readable manifest linking each file to its input component, source and SHA-256. It is not a license-policy or compliance decision.

## Install and use

The tool targets .NET 10 LTS. Use the .NET 10 SDK to install or build it.

```sh
dotnet tool install --global SBOM.Licenses
sbom-licenses ./sbom.json ./licenses
sbom-licenses ./sbom.json ./licenses --strict
sbom-licenses ./sbom.json ./licenses --strict --offline --config ./license-export.json
```

Generate your SBOM separately from the project you intend to ship. Run restore first, then point the tool at the SBOM for that build. This is a .NET CLI tool, not an MSBuild task; invoke it in your pipeline before collecting the distribution artifacts. Use a fresh output directory for each release build. Copy only files listed in a complete manifest, not files matched by a wildcard.

## What counts as evidence

1. A versioned `pkg:nuget/<id>@<version>` is authoritative for the lookup; the tool checks the matching `.nuspec` ID and version inside the package. NuGet's normalization rules apply. Unsupported ecosystems and PURL qualifiers are reported rather than silently mapped to NuGet. In non-strict mode only, an entry without a PURL can be tried by name/version, and its result is advisory.
2. Source order: an explicitly configured directory of `.nupkg` files, NuGet's global packages folder, then an enabled remote feed. The global cache uses `NUGET_PACKAGES` or NuGet's user-level settings/default cache. A `NuGet.Config` in the SBOM directory or working directory does not redirect that cache. If restore uses a project-specific cache, set the same `NUGET_PACKAGES` for restore and export, or set an explicit trusted `PackageDirectory`. If a local file exists but has mismatched metadata, the tool reports an error instead of silently substituting a remote copy. In strict mode remote package downloads are disabled unless explicitly enabled. A public package with the same ID/version is not necessarily the exact binary used in a private restore.
3. For `<license type="file">`, use the exact declared file in the ZIP. For `type="expression"`, keep the full SPDX expression and obtain standard license and exception texts from the configured directory or the pinned SPDX License List revision. `OR` remains a choice even though all alternatives are exported. Recognized packaged root license/notice files are preserved as applicable. A standard SPDX template does not supply missing package-specific copyright notices; review the manifest and distribution obligations separately. Custom expressions without resolvable text are not guessed.
4. Without a declaration, recognized root license files are advisory. URLs from the SBOM are ignored by default. In non-strict mode you can explicitly allow HTTPS hosts or enable unversioned GitHub repository hints; those results are always advisory. Arbitrary URL redirects are not followed. Download size, timeout and parallelism are bounded.

The reader checks the format at the root and visits nested CycloneDX components, including children of the metadata product. It does not treat the metadata product itself as a dependency. In SPDX, one explicitly described package with no PURL is reported as the document subject when other package rows exist; a sole row or ambiguous set of described packages is not dropped. Original SBOM license declarations are retained as input evidence, not silently equated with the package license. See [NuGet's license metadata documentation](https://learn.microsoft.com/en-us/nuget/reference/nuspec#license) and the [SPDX License List](https://spdx.org/licenses/).

### Strict mode and the manifest

`licenses.manifest.json` contains one row per SBOM component. Status is `resolved`, `advisory`, `excluded`, `subject`, or `unresolved`. It includes the reasons for non-resolution and the package SHA-256 where available. Manifest-relative filenames are safe and tied to the component identity and evidence source. A previous file counts only if it matches the freshly resolved bytes; strict mode does not overwrite differing output and rejects unrelated existing files.

| Exit code | Meaning |
| --- | --- |
| 0 | Scan finished. In strict mode this also means at least one eligible component was found, every eligible component is resolved, and the output has no stale files. In non-strict mode inspect the manifest for advisory, excluded or empty results. |
| 1 | Unresolved components or, in strict mode, a coverage/output failure. |
| 2 | Invalid input/configuration, execution failure or cancellation. |

When a CycloneDX component explicitly names a `.nupkg` via `bsi:component:filename`, the tool checks all supplied SHA-256/SHA-512 digests against the archive before reading its license. Otherwise, a checksum may refer to a different file (for example a DLL), so it is preserved without enforcing it by default. For SBOM producers that guarantee archive-level component hashes, set `AssumeComponentHashesAreNuGetArchiveDigests` in the trusted config. The manifest distinguishes verified, missing, unverified-scope and unsupported digests. Strict mode fails when the checksum scope is the NuGet archive and the SBOM supplies digests, but none is SHA-256 or SHA-512. An SBOM without a digest is still allowed. Use the original release artifact when the SBOM hashes it: the repository-signed NuGet.org download can have different bytes.

An exclusion is explicit, never a successful resolution. The manifest is marked incomplete before processing starts and is replaced atomically. Treat `complete: true` as evidence that the tool resolved the configured scope, not as legal compliance.

## Configuration

Pass a **trusted** config file explicitly with `--config`. An ambient `appsettings.json` in the input repository is no longer loaded automatically. Positional paths override config paths. Example:

```json
{
  "LicenseDownloader": {
    "Strict": true,
    "Offline": true,
    "PackageDirectory": "./restored-nupkgs",
    "SpdxTextDirectory": "./spdx-license-list-data",
    "ExcludedPackagePatterns": [],
    "MaxParallelism": 4
  }
}
```

- `PackageDirectory`: optional directory containing files named `id.normalized-version.nupkg` (lowercase, matching the NuGet cache convention).
- `SpdxTextDirectory`: optional trusted SPDX License List Data checkout or copy with `text/<identifier>.txt`; use the [pinned revision](https://github.com/spdx/license-list-data/tree/31ba1a50e5397e00a304dbadc76531740e89ee48) for reproducibility. Offline mode does not download SPDX texts.
- `Offline`: no HTTP calls. Strict mode by itself can still fetch pinned SPDX templates.
- `NuGetServiceIndex`: optional HTTPS v3 index with an accessible `PackageBaseAddress/3.0.0` resource. Defaults to NuGet.org for enabled remote downloads. Add other trusted resource hosts to `AllowedHosts` when needed. For authenticated feeds, use the cache from your authenticated restore or supply the restored packages; the tool does not read or forward feed credentials.
- `AllowRemotePackagesInStrictMode`: defaults to false. Enable only if the remote source is authoritative for the packages that shipped.
- `AllowedHosts`: exact HTTPS host names, also opting in to non-strict direct license hints from those hosts.
- `AllowRepositoryHints`: defaults to false. Optionally supply `GITHUB_TOKEN` for GitHub API requests. This token is only used for `api.github.com`.
- `OutputDirectory`, `SbomPath`, `CreateOutputDirectoryIfNotExists` and `OverwriteExistingFiles` remain configurable. Overwrite applies only outside strict mode. Exclusions match package names with `*`/ `?`; no packages are excluded by default.

## Develop

```sh
dotnet test SBOM.Licenses.slnx -c Release
dotnet pack src/SBOM.Licenses -c Release -o artifacts
python3 eng/smoke-test-tool.py artifacts
```

See [CONTRIBUTING.md](CONTRIBUTING.md) and [LICENSE](LICENSE).
