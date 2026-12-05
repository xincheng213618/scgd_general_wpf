"""Desktop delivery of camera SDK files installed on demand."""

import hashlib
import json
import re
from dataclasses import dataclass
from pathlib import Path


MANIFEST_PATH = Path(__file__).resolve().parent.parent / "DLL" / "scgd_internal_dll" / "optional-camera-runtimes.json"


@dataclass(frozen=True)
class OptionalCameraRuntime:
    source_path: Path
    remote_folder: str
    sha256: str
    length: int

    def validate_payload(self) -> None:
        if self.source_path.stat().st_size != self.length:
            raise ValueError(f"Optional camera runtime size does not match its manifest: {self.source_path}")
        with self.source_path.open("rb") as payload:
            if hashlib.file_digest(payload, "sha256").hexdigest() != self.sha256:
                raise ValueError(f"Optional camera runtime SHA-256 does not match its manifest: {self.source_path}")


def load_optional_camera_runtimes(manifest_path: Path = MANIFEST_PATH) -> tuple[OptionalCameraRuntime, ...]:
    manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    packages = manifest.get("packages") if isinstance(manifest, dict) else None
    if not isinstance(packages, list) or not packages:
        raise ValueError(f"Missing optional camera runtime packages in {manifest_path}")

    runtimes: list[OptionalCameraRuntime] = []
    filenames: set[str] = set()
    for package in packages:
        if not isinstance(package, dict):
            raise ValueError(f"Invalid optional camera runtime package in {manifest_path}")
        model = package.get("model")
        relative_path = package.get("relativePath")
        sha256 = package.get("sha256")
        length = package.get("length")
        if (not isinstance(model, str) or not re.fullmatch(r"[A-Z0-9_]+", model)
                or not isinstance(sha256, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", sha256)
                or type(length) is not int or length <= 0):
            raise ValueError(f"Invalid optional camera runtime metadata in {manifest_path}")
        sha256 = sha256.lower()
        remote_folder = f"Tool/CameraRuntime/{model}/{sha256}"
        if not isinstance(relative_path, str) or not relative_path.startswith(f"{remote_folder}/"):
            raise ValueError(f"Invalid optional camera runtime download path in {manifest_path}")
        filename = relative_path[len(remote_folder) + 1:]
        if not re.fullmatch(r"[A-Za-z0-9_-]+\.dll", filename, re.IGNORECASE) or filename.casefold() in filenames:
            raise ValueError(f"Invalid or duplicate optional camera runtime filename in {manifest_path}")
        filenames.add(filename.casefold())
        runtimes.append(OptionalCameraRuntime(manifest_path.parent / filename, remote_folder, sha256, length))
    return tuple(runtimes)


def optional_camera_runtime_output_paths() -> set[str]:
    return {
        f"{prefix}{runtime.source_path.name.casefold()}"
        for runtime in load_optional_camera_runtimes()
        for prefix in ("", "runtimes/win-x64/native/")
    }
