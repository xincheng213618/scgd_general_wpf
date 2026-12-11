import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from services.docs_site import _read_doc_excerpt, _source_markdown_files, docs_index_signature


class DocsSourceScanTests(unittest.TestCase):
    def test_scan_prunes_generated_and_dependency_directories_before_opening_them(self):
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory)
            visible = [".hidden/.note.md", "guide/intro.md", ".md", "CHANGELOG.MD"]
            ignored = [".vitepress/dist/changes.md", "guide/node_modules/manual.md"]
            for relative in visible + ignored:
                path = source / relative
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text("# Fixture", encoding="utf-8")

            scan = os.scandir

            def scan_source(path):
                relative = Path(path).relative_to(source)
                self.assertTrue({".vitepress", "node_modules"}.isdisjoint(relative.parts))
                return scan(path)

            with patch("services.docs_site.os.scandir", side_effect=scan_source):
                expected = {relative for relative in visible if os.path.normcase(relative).endswith(".md")}
                self.assertEqual({path.relative_to(source).as_posix() for path in _source_markdown_files(source)}, expected)
                signature = docs_index_signature(source)
                (source / ignored[0]).write_text("# New generated output", encoding="utf-8")
                (source / ignored[1]).write_text("# New dependency docs", encoding="utf-8")
                self.assertEqual(docs_index_signature(source), signature)
                (source / "guide/intro.md").write_text("# Updated fixture", encoding="utf-8")
                self.assertNotEqual(docs_index_signature(source), signature)


class DocsExcerptTests(unittest.TestCase):
    def _excerpt(self, markdown: str, title: str = "文档标题") -> str:
        with tempfile.TemporaryDirectory() as td:
            path = Path(td) / "doc.md"
            path.write_text(markdown, encoding="utf-8")
            return _read_doc_excerpt(path, title)

    def test_uses_the_first_prose_paragraph_only(self):
        excerpt = self._excerpt(
            "# 文档标题\n\n"
            "第一段介绍 [部署概览](./overview.md) 与 `ColorVision/Update/`。\n\n"
            "## 后续章节\n\n"
            "这里不是首页摘要。\n"
        )

        self.assertEqual(excerpt, "第一段介绍 部署概览 与 ColorVision/Update/。")

    def test_skips_fenced_code_before_finding_prose(self):
        excerpt = self._excerpt(
            "---\ntitle: 文档标题\n---\n\n"
            "```mermaid\nflowchart LR\nA --> B\n```\n\n"
            "这才是应该展示的文档摘要。\n"
        )

        self.assertEqual(excerpt, "这才是应该展示的文档摘要。")
        self.assertNotIn("mermaid", excerpt)
        self.assertNotIn("-->", excerpt)

    def test_skips_indented_code_blocks(self):
        excerpt = self._excerpt(
            "# 文档标题\n\n"
            "    dotnet build ColorVision.csproj\n\n"
            "面向用户的构建说明。\n"
        )

        self.assertEqual(excerpt, "面向用户的构建说明。")


if __name__ == "__main__":
    unittest.main()
