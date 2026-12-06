# Incremental builds can leave retired files in the desktop output.
RETIRED_DESKTOP_OUTPUT_PATHS = frozenset({
    "runtimes/win-x64/native/pthreadvc2.dll",
    "tools/spectrum/zadig-2.4.exe",
    "tools/spectrum/zadig-notice.txt",
})
