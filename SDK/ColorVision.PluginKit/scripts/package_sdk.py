"""Package the standalone development guides, independently of cvplugin and its upload configuration."""

from pathlib import Path
from shutil import copyfile
from zipfile import ZIP_DEFLATED, ZipFile


SDK_ROOT = Path(__file__).resolve().parents[1]
SDK_FILES = ("AGENTS.md", "README.md", "LICENSE.txt", "docs/ColorVision.Plugin.SDK.md")


def package_sdk(output: Path) -> Path:
    # Keep the guides readable beside the optional executable, but never zip the entire build directory.
    for name in SDK_FILES:
        target = output / name
        target.parent.mkdir(parents=True, exist_ok=True)
        copyfile(SDK_ROOT / name, target)

    archive = output / "ColorVision.PluginKit.zip"
    with ZipFile(archive, "w", ZIP_DEFLATED) as package:
        for name in SDK_FILES:
            package.write(output / name, name)
    return archive


if __name__ == "__main__":
    print(package_sdk(SDK_ROOT / "dist"))
