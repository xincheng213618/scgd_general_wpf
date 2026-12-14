"""Validate the repository's explicit license boundaries. Requires Python 3.11+."""

import argparse
from pathlib import Path
import re
import tomllib


ROOT = Path(__file__).resolve().parents[1]
DEFAULT = "LicenseRef-ColorVision"
ALGORITHM = "LicenseRef-ColorVision-Algorithm"
SPDX_KEY = "SPDX-License-Identifier"
LICENSES = {DEFAULT, ALGORITHM, "MIT", "Apache-2.0"}
CORE_DIRS = (
    "Native/opencv_helper/algorithm",
    "UI/ColorVision.ImageEditor/Algorithms/DisplayMetrology",
)
CORE_PATTERNS = (
    "UI/ColorVision.Core/*LuminousArea*.cs",
    "UI/ColorVision.Core/RawColorTransform.cs",
    "Engine/ColorVision.Engine/Services/POI/RawColorMeasurementSource*.cs",
    "Engine/ColorVision.Engine/Services/Devices/Camera/Local/ColorCalibrationSnapshot.cs",
    "Engine/ColorVision.Engine/Services/Devices/Camera/Local/LocalFrameCalibrationService.cs",
)


def read_mapping(root: Path) -> dict[str, str]:
    config = tomllib.loads((root / "REUSE.toml").read_text(encoding="utf-8-sig"))
    if config.get("version") != 1:
        raise ValueError("Expected REUSE.toml version 1")
    mapping = {}
    for section in config["annotations"]:
        license_id = section[SPDX_KEY]
        paths = section["path"]
        if license_id not in LICENSES or not isinstance(paths, list) or not paths:
            raise ValueError(f"Invalid license or path list: {license_id}")
        for name in paths:
            if not isinstance(name, str) or not re.fullmatch(r"[A-Za-z0-9_./-]+", name) or any(
                part in ("", ".", "..") for part in name.split("/")
            ):
                raise ValueError(f"Expected exact repository-relative path: {name}")
            if name in mapping:
                raise ValueError(f"Duplicate license assignment: {name}")
            path = root / name
            if not path.is_file() or not path.resolve().is_relative_to(root.resolve()):
                raise ValueError(f"Missing or external file: {name}")
            if license_id == "MIT" and (
                not name.startswith(("SDK/", "UI/ColorVision.Common/Interfaces/"))
                or "/ThirdPartyNotices/" in name or name.endswith("/shared_files.json")
            ):
                raise ValueError(f"Outside MIT scope: {name}")
            if license_id == "Apache-2.0" and not name.startswith((
                "UI/ColorVision.UI/Controls/", "UI/ColorVision.Themes/Controls/",
            )):
                raise ValueError(f"Outside Apache-2.0 scope: {name}")
            mapping[name] = license_id
    return mapping


def core_files(root: Path) -> set[str]:
    files = {path for folder in CORE_DIRS for path in (root / folder).rglob("*")
             if path.suffix.lower() in {".cpp", ".h", ".hpp", ".cu", ".cs"}}
    files.update(path for pattern in CORE_PATTERNS for path in root.glob(pattern))
    return {p.relative_to(root).as_posix() for p in files}


def check_sources(root: Path, mapping: dict[str, str]) -> None:
    for name in core_files(root):
        if mapping.get(name) != ALGORITHM:
            raise ValueError(f"Check core algorithm license: {name}")
    for name, license_id in mapping.items():
        if not name.endswith((".cs", ".h", ".hpp", ".cpp", ".cu", ".py", ".xaml")):
            continue
        text = (root / name).read_text(encoding="utf-8-sig")
        identifiers = re.findall(rf"^[ \t]*(?://|#|/\*|<!--)\s*{SPDX_KEY}:[ \t]*(.+?)[ \t]*(?:\*/|-->)?$", text, re.M)
        if identifiers and any(item.strip() != license_id for item in identifiers):
            raise ValueError(f"License header conflicts with REUSE.toml: {name}")
        if license_id == ALGORITHM and not re.match(
            rf"// Author: \S[^\n]*\n// {SPDX_KEY}: {ALGORITHM}\n", text
        ):
            raise ValueError(f"Missing algorithm author or license header: {name}")


def check_texts(root: Path, *, sync: bool = False) -> None:
    agreement = (root / "docs/05-resources/legal/software-agreement.md").read_text(encoding="utf-8")
    title = "ColorVision 软件许可协议"
    _, heading, body = agreement.partition(f"\n## {title}\n")
    if not heading or "**14. 适用版本、既有许可与法定权利**" not in body:
        raise ValueError("Default agreement is missing or incomplete")
    plain = re.sub(r"\[([^\]]+)\]\(([^)]+)\)", r"\1 (\2)", body.replace("**", ""))
    mit = (root / "LICENSES/MIT.txt").read_text(encoding="utf-8")
    copies = {
        f"LICENSES/{DEFAULT}.txt": f"{title}\n{plain.rstrip()}\n",
        "SDK/ColorVision.FlowPoi.Client.Net48/LICENSE.txt": mit,
        "SDK/ColorVision.PluginKit/LICENSE.txt": mit,
    }
    for name, expected in copies.items():
        target = root / name
        if target.exists() and target.read_text(encoding="utf-8") == expected:
            continue
        if not sync:
            raise ValueError(f"License copy out of date: {name} (review and run --sync)")
        target.write_text(expected, encoding="utf-8", newline="\n")
    index = (root / "LICENSE.md").read_text(encoding="utf-8")
    for license_id in LICENSES:
        path = f"LICENSES/{license_id}.txt"
        if f"({path})" not in index or not (root / path).read_text(encoding="utf-8").strip():
            raise ValueError(f"Missing license text or link: {path}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sync", action="store_true", help="Update the plain text agreement and SDK license copies")
    args = parser.parse_args()
    try:
        mapping = read_mapping(ROOT)
        if set(mapping.values()) != LICENSES:
            raise ValueError("Expected all four license groups")
        check_sources(ROOT, mapping)
        check_texts(ROOT, sync=args.sync)
    except (KeyError, OSError, ValueError) as error:
        parser.error(str(error))
    for license_id in sorted(LICENSES):
        print(f"{license_id}: {list(mapping.values()).count(license_id)} explicit paths")


if __name__ == "__main__":
    main()
