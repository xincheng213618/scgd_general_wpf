"""Read-only, bounded views of individual diagnostic attachments. Never extract files."""
from __future__ import annotations

import codecs
import os
import re
import stat
import struct
import zipfile
import zlib
from collections import Counter
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path
from typing import BinaryIO

from services.feedback_admin import resolve_feedback_attachment

_TEXT_BYTES = 128 * 1024
_LIST_LIMIT = 1000
_DIRECTORY_BYTES = 1024 * 1024
_SCAN_BYTES = 16 * 1024 * 1024
_TEXT_NAME = re.compile(r"\.(?:txt|log(?:\.[0-9]+)?)\Z", re.IGNORECASE)
_PRIVATE_PATH = re.compile(
    r"config|settings|database|license|credential|password|secret|token|(?:private|api|access)[-_ ]?key|"
    r"\.(?:ini|xml|env|json|yaml|yml|sql|db|lic|pfx|pem|key)\.|密码|密钥|令牌|许可证|配置", re.IGNORECASE,
)
_PRIVATE_LINE = re.compile(
    r"(?:authorization|authentication|credentials?|cookie|password|passwd|pwd|secret|token|"
    r"(?:private|api|access)[-_ ]?key|connection[-_ ]?string|commandline|x-feedback-upload|"
    r"""密码|密钥|令牌)["']?[ \t]*[:=：]|\bbearer[ \t]+""", re.IGNORECASE,
)
_CONTROL = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f]")


class PreviewError(Exception):
    def __init__(self, status: int, message: str):
        super().__init__(message)
        self.status = status
        self.code = {
            400: "preview_bad_request", 413: "preview_too_large", 415: "preview_unsupported", 422: "preview_invalid",
        }[status]


class _ZipReader:
    """Bound the actual reads, including the central directory read inside ZipFile.__init__."""

    def __init__(self, stream: BinaryIO):
        self._stream = stream
        self.seek = stream.seek
        self.seekable = stream.seekable
        self.tell = stream.tell
        # The directory, ZIP headers and compressed input are separate from the output budget.
        self._remaining = _SCAN_BYTES + 2 * _DIRECTORY_BYTES

    def read(self, size: int = -1) -> bytes:
        limit = min(_DIRECTORY_BYTES, self._remaining)
        if size > limit:
            raise PreviewError(413, "ZIP 目录或压缩数据过大，请下载原附件查看")
        # Some Python versions read the ZIP comment with an unsized read near EOF.
        data = self._stream.read(size if size >= 0 else limit + 1)
        if len(data) > limit:
            raise PreviewError(413, "ZIP 读取量超过预览上限，请下载原附件查看")
        self._remaining -= len(data)
        return data


def _valid_name(name: str) -> bool:
    return (0 < len(name) <= 512 and name.isprintable() and ":" not in name and "\\" not in name
            and all(part and not part.startswith(".") and not part.endswith((".", " ")) for part in name.split("/")))


def _text_restriction(name: str) -> str | None:
    if not _TEXT_NAME.search(name):
        return "仅预览日志和纯文本"
    if _PRIVATE_PATH.search(name):
        return "可能包含敏感配置"
    return None


def _decode(data: bytes, prefix: bytes, segment: str) -> tuple[str, str]:
    if prefix.startswith(codecs.BOM_UTF16_LE):
        encodings = ("utf-16-le",)
    elif prefix.startswith(codecs.BOM_UTF16_BE):
        encodings = ("utf-16-be",)
    elif prefix.startswith(codecs.BOM_UTF8):
        encodings = ("utf-8",)
    else:
        encodings = ("utf-8", "gb18030")

    for encoding in encodings:
        # A byte boundary can split the first or last character in the excerpt.
        step = 2 if encoding.startswith("utf-16") else 1
        for start in range(0, 4 if segment == "tail" else 1, step):
            try:
                text = codecs.getincrementaldecoder(encoding)().decode(data[start:], final=segment != "head")
            except UnicodeDecodeError as exc:
                if exc.start:
                    break
                continue
            if not _CONTROL.search(text):
                return text.removeprefix("\ufeff"), encoding.upper()
            break
    raise PreviewError(415, "文件含有二进制数据或不支持的文本编码")


def _text_preview(stream: BinaryIO, size: int, *, archived: bool) -> dict:
    prefix = stream.read(min(size, 4))
    expected = min(_TEXT_BYTES, size)
    segment = "full"
    if archived and size > _SCAN_BYTES:
        # Seeking to the end of a deflated member would inflate the entire file.
        segment = "head"
    elif size > _TEXT_BYTES:
        segment = "tail"
    if segment == "tail":
        # A token label can fall just outside the excerpt while its value is inside it.
        # Read a small amount of context for redaction only, never return those bytes.
        expected = min(_TEXT_BYTES + 1024, size)
        offset = size - expected
        if archived:
            remaining = offset - len(prefix)
            while remaining > 0:
                block = stream.read(min(_TEXT_BYTES, remaining))
                if not block:
                    raise PreviewError(422, "ZIP 文件内容不完整")
                remaining -= len(block)
            data = prefix[offset:] if offset < len(prefix) else b""
        else:
            stream.seek(offset)
            data = b""
    else:
        data = prefix
    data += stream.read(expected - len(data))
    if len(data) != expected:
        raise PreviewError(422, "文件内容不完整，请刷新附件后重试")

    text, encoding = _decode(data[-_TEXT_BYTES:], prefix, segment)
    context = data[:-_TEXT_BYTES].decode(encoding, errors="ignore").replace("\r", "\n").rpartition("\n")[-1]
    # Best effort for common log fields only. Treat all remaining text as private diagnostics.
    lines = text.splitlines(keepends=True)
    redacted = 0
    for index, line in enumerate(lines):
        if _PRIVATE_LINE.search(context + line if index == 0 else line):
            lines[index] = "[已隐藏]" + line[len(line.rstrip("\r\n")):]
            redacted += 1
    return {
        "kind": "text", "size_bytes": size, "encoding": encoding, "text": "".join(lines),
        "truncated": segment != "full", "range": segment, "redacted_lines": redacted,
    }


def member_restriction(item: zipfile.ZipInfo, duplicate: bool) -> str | None:
    if not _valid_name(item.filename) or item.orig_filename != item.filename:
        return "ZIP 内文件名无效"
    if duplicate:
        return "ZIP 内存在重名文件"
    if stat.S_IFMT(item.external_attr >> 16) not in (0, stat.S_IFREG) or item.external_attr & 0x10:
        return "仅支持普通文件"
    if item.flag_bits & (1 | 0x20 | 0x40):
        return "不支持加密或补丁文件"
    if item.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED):
        return "不支持此压缩方式"
    return None


def log_sample(archive: zipfile.ZipFile, item: zipfile.ZipInfo, duplicate: bool) -> tuple[str, bool] | None:
    """Use only the previewable, redacted first 128 KiB for a bounded log inventory."""
    if member_restriction(item, duplicate) or _text_restriction(item.filename):
        return None
    with archive.open(item) as stream:
        size = min(_TEXT_BYTES, item.file_size)
        data = stream.read(size)
        if len(data) != size:
            raise PreviewError(422, "ZIP 文件内容不完整")
        partial = item.file_size > size
        text, _ = _decode(data, data[:4], "head" if partial else "full")
        lines = text.splitlines(keepends=True)
        if partial and lines and not lines[-1].endswith(("\r", "\n")):
            lines.pop()
        return "".join(line for line in lines if not _PRIVATE_LINE.search(line)), partial


def _archive_preview(archive: zipfile.ZipFile, entry: str | None) -> dict:
    files = [item for item in archive.infolist() if not item.filename.endswith("/")]
    counts = Counter(item.filename for item in files)
    entries = {}
    for item in files:
        name = item.filename
        if entry is not None and name != entry:
            continue
        if not _valid_name(name) or item.orig_filename != name:
            continue
        reason = member_restriction(item, counts[name] > 1) or _text_restriction(name)
        if entry is not None:
            if reason:
                raise PreviewError(415, reason)
            with archive.open(item) as stream:
                return {"entry": name, **_text_preview(stream, item.file_size, archived=True)}
        summary = {"name": name, "size_bytes": item.file_size, "previewable": not reason}
        if reason:
            summary["reason"] = reason
        entries[name] = summary
    if entry is not None:
        raise FileNotFoundError
    # Prefer logs to non-previewable files while keeping the collector's order within each group.
    visible = sorted(entries.values(), key=lambda row: not row["previewable"])[:_LIST_LIMIT]
    return {"kind": "archive", "entries": visible, "total": len(files), "truncated": len(visible) < len(files)}


@contextmanager
def _open_file(target: Path) -> Iterator[tuple[BinaryIO, int]]:
    named = target.lstat()
    if not stat.S_ISREG(named.st_mode) or getattr(named, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise FileNotFoundError
    with target.open("rb") as stream:
        opened = os.fstat(stream.fileno())
        if not os.path.samestat(named, opened):
            raise FileNotFoundError
        yield stream, opened.st_size


@contextmanager
def open_feedback_archive(target: Path) -> Iterator[zipfile.ZipFile]:
    if not _valid_name(target.name) or not target.name.casefold().endswith(".zip"):
        raise FileNotFoundError
    with _open_file(target) as (stream, _):
        try:
            with zipfile.ZipFile(_ZipReader(stream)) as archive:
                yield archive
        except (zipfile.BadZipFile, EOFError, OverflowError, RuntimeError, ValueError, struct.error, zlib.error) as exc:
            raise PreviewError(422, "ZIP 无法解析或文件校验失败，请下载原附件核对") from exc


def preview_feedback_attachment(storage: Path, feedback_id: str, filename: str, entry: str | None = None) -> dict:
    if not _valid_name(filename) or "/" in filename or (entry is not None and not _valid_name(entry)):
        raise FileNotFoundError
    target = resolve_feedback_attachment(storage, feedback_id, filename)
    if filename.casefold().endswith(".zip"):
        with open_feedback_archive(target) as archive:
            result = _archive_preview(archive, entry)
    else:
        with _open_file(target) as (stream, size):
            if entry is not None:
                raise PreviewError(400, "只有 ZIP 附件支持选择包内文件")
            reason = _text_restriction(filename)
            if reason:
                raise PreviewError(415, reason)
            result = _text_preview(stream, size, archived=False)
    return {"filename": filename, **result}
