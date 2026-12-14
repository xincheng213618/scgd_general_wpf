import os
from pathlib import Path
from typing import NamedTuple


def installer_project_directory() -> Path:
    return Path(os.environ.get("USERPROFILE") or Path.home()) / "Documents" / "Advanced Installer" / "Projects" / "ColorVision"


class DesktopTool(NamedTuple):
    folder: str
    size: int
    sha256: str


# Only these APPDIR-relative paths are sourced from the installer project or the tool catalog.
DESKTOP_TOOLS = {
    "Assets/InstallTool/Everything-1.4.1.1032.x64-Setup.exe": DesktopTool(
        "Tool/Everything", 1998736, "c42efad041d4c0bb4d4ac97ae7cbe89f153ec1fe078772392e749c7f5d5282d3",
    ),
    "Assets/InstallTool/winrar-x64-720sc.exe": DesktopTool(
        "Tool/Winrar", 4029011, "e42e3c34242288e18a9aa32f6148e6aad0faf8d7790b96502888d0fcc71ee166",
    ),
    "Assets/Tool/sscom5.13.1.exe": DesktopTool(
        "Tool/SSCOM", 451072, "51ea245a3d07436a86a4449b2791c1f37fa60e181dd128e8d7dd79cc1ad836ce",
    ),
}

# Incremental builds can leave retired files in the desktop output.
RETIRED_DESKTOP_OUTPUT_PATHS = frozenset({
    "runtimes/win-x64/native/pthreadvc2.dll",
    "tools/spectrum/zadig-2.4.exe",
    "tools/spectrum/zadig-notice.txt",
})
