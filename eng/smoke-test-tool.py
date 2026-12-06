"""Install the packed tool and exercise its public CLI without a feed or network."""
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile


def run(*args, expected=0, cwd, env=None):
    result = subprocess.run(args, cwd=cwd, text=True, capture_output=True, check=False, env=env)
    if result.returncode != expected:
        raise RuntimeError(f"{args} returned {result.returncode} instead of {expected}\n{result.stdout}\n{result.stderr}")


def main(artifacts):
    artifacts = artifacts.resolve()
    with tempfile.TemporaryDirectory() as temp_dir:
        root = Path(temp_dir)
        feed_config = root / "NuGet.config"
        feed_config.write_text(
            '<configuration><packageSources><clear /></packageSources></configuration>', encoding="utf-8"
        )
        run("dotnet", "tool", "install", "SBOM.Licenses", "--tool-path", str(root / "tool"),
            "--prerelease", "--add-source", str(artifacts), "--configfile", str(feed_config), cwd=root,
            env={**os.environ, "NUGET_PACKAGES": str(root / "tool-cache")})
        tool = root / "tool" / ("sbom-licenses.exe" if sys.platform == "win32" else "sbom-licenses")
        config = root / "license-export.json"
        config.write_text(json.dumps({"LicenseDownloader": {"PackageDirectory": str(root)}}), encoding="utf-8")
        with zipfile.ZipFile(root / "sample.1.0.0.nupkg", "w") as archive:
            archive.writestr("sample.nuspec", '<package><metadata><id>Sample</id><version>1.0.0</version>'
                            '<license type="file">legal/terms.txt</license></metadata></package>')
            archive.writestr("legal/terms.txt", "package-specific terms")
        sbom = root / "bom.json"
        sbom.write_text(json.dumps({"spdxVersion": "SPDX-2.3", "packages": [{
            "name": "Sample", "versionInfo": "1.0.0", "comment": "CycloneDX", "externalRefs": [
                {"referenceCategory": "PACKAGE-MANAGER", "referenceType": "purl", "referenceLocator": "pkg:nuget/Sample@1.0.0"}
            ]
        }]}), encoding="utf-8")
        output = root / "licenses"
        args = (str(tool), str(sbom), str(output), "--strict", "--offline", "--config", str(config))
        run(*args, cwd=root)
        manifest = output / "licenses.manifest.json"
        record = json.loads(manifest.read_text(encoding="utf-8"))
        assert record["complete"] is True
        item, = record["components"]
        assert item["status"] == "resolved"
        evidence, = item["files"]
        content = (output / evidence["file"]).read_bytes()
        assert content == b"package-specific terms"
        assert hashlib.sha256(content).hexdigest() == evidence["sha256"]
        run(*args, cwd=root)  # unchanged managed output is safe to reuse
        (output / evidence["file"]).write_text("stale text", encoding="utf-8")
        run(*args, cwd=root, expected=1)
        assert not json.loads(manifest.read_text(encoding="utf-8"))["complete"]
        sbom.write_text('{"bomFormat":"CycloneDX","components":[]}', encoding="utf-8")
        run(*args, cwd=root, expected=1)
        assert not json.loads(manifest.read_text(encoding="utf-8"))["complete"]
        sbom.write_text('{"data":{"bomFormat":"CycloneDX"}}', encoding="utf-8")
        run(*args, cwd=root, expected=2)
        dependency = {
            "SPDXID": "SPDXRef-Dependency", "name": "Sample", "versionInfo": "1.0.0",
            "externalRefs": [{"referenceCategory": "PACKAGE-MANAGER", "referenceType": "purl",
                              "referenceLocator": "pkg:nuget/Sample@1.0.0"}],
        }
        spdx = {
            "spdxVersion": "SPDX-2.3", "SPDXID": "SPDXRef-DOCUMENT",
            "packages": [{"SPDXID": "SPDXRef-Product", "name": "Product"}, dependency],
        }
        for metadata in (
            {"documentDescribes": ["SPDXRef-Product"]},
            {"relationships": [{"spdxElementId": "SPDXRef-DOCUMENT", "relationshipType": "DESCRIBES",
                                "relatedSpdxElement": "SPDXRef-Product"}]},
        ):
            sbom.write_text(json.dumps({**spdx, **metadata}), encoding="utf-8")
            subject_output = root / "subject"
            run(str(tool), str(sbom), str(subject_output), "--strict", "--offline", "--config", str(config), cwd=root)
            report = json.loads((subject_output / manifest.name).read_text(encoding="utf-8"))
            assert report["complete"]
            assert [entry["status"] for entry in report["components"]] == ["subject", "resolved"]

        package_path = root / "sample.1.0.0.nupkg"
        archive = package_path.read_bytes()
        archive_output = root / "archive"
        args = (str(tool), str(sbom), str(archive_output), "--strict", "--offline", "--config", str(config))
        component = {
            "name": "Sample", "version": "1.0.0", "purl": "pkg:nuget/Sample@1.0.0",
            "properties": [{"name": "bsi:component:filename", "value": package_path.name}],
            "hashes": [{"alg": "SHA-256", "content": hashlib.sha256(archive).hexdigest()},
                       {"alg": "SHA-512", "content": hashlib.sha512(archive).hexdigest()}],
        }
        sbom.write_text(json.dumps({"bomFormat": "CycloneDX", "components": [component]}), encoding="utf-8")
        run(*args, cwd=root)
        assert json.loads((archive_output / manifest.name).read_text(encoding="utf-8"))["components"][0]["archiveDigestStatus"] == "matched"
        with zipfile.ZipFile(package_path, "a") as replacement:
            replacement.writestr("build-info.txt", "different archive with the same package identity")
        run(*args, cwd=root, expected=1)
        report = json.loads((archive_output / manifest.name).read_text(encoding="utf-8"))
        assert not report["complete"]
        assert report["components"][0]["archiveDigestStatus"] == "mismatch"

        del component["properties"]  # An unlabelled component hash may refer to a DLL, not the nupkg.
        sbom.write_text(json.dumps({"bomFormat": "CycloneDX", "components": [component]}), encoding="utf-8")
        run(*args, cwd=root)
        report = json.loads((archive_output / manifest.name).read_text(encoding="utf-8"))
        assert report["components"][0]["archiveDigestStatus"] == "scope-not-verified"
        config.write_text(json.dumps({"LicenseDownloader": {
            "PackageDirectory": str(root), "AssumeComponentHashesAreNuGetArchiveDigests": True,
        }}), encoding="utf-8")
        run(*args, cwd=root, expected=1)
        print("Installed-tool smoke: export, stale/empty input, SPDX subject and archive digests verified.")


if __name__ == "__main__":
    main(Path(sys.argv[1]))
