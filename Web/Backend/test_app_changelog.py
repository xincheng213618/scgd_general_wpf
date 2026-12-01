import unittest

import app_changelog


class AppChangelogTests(unittest.TestCase):
    def test_paginate_changelog_markdown_keeps_preamble_and_bounds_sections(self):
        text = "# CHANGELOG\n\n" + "\n".join(
            f"## [{index}.0.0] 2026.01.{index:02d}\n\n- change {index}\n"
            for index in range(1, 6)
        )

        first = app_changelog.paginate_changelog_markdown(text, page=1, page_size=2)
        middle = app_changelog.paginate_changelog_markdown(text, page=2, page_size=2)
        last = app_changelog.paginate_changelog_markdown(text, page=99, page_size=2)

        self.assertIn("# CHANGELOG", first["markdown"])
        self.assertIn("[1.0.0]", first["markdown"])
        self.assertIn("[2.0.0]", first["markdown"])
        self.assertNotIn("[3.0.0]", first["markdown"])
        self.assertNotIn("# CHANGELOG", middle["markdown"])
        self.assertIn("[3.0.0]", middle["markdown"])
        self.assertIn("[4.0.0]", middle["markdown"])
        self.assertEqual(last["page"], 3)
        self.assertIn("[5.0.0]", last["markdown"])
        self.assertEqual(last["total_entries"], 5)
        self.assertEqual(last["total_pages"], 3)
        self.assertEqual(last["page_entry_count"], 1)
        self.assertTrue(last["has_previous"])
        self.assertFalse(last["has_next"])

    def test_parse_changelog_entries_extracts_versions_dates_and_items(self):
        text = """# CHANGELOG\n\n## [1.2.0.1] 2026.03.24\n\n1.新增插件市场\n2.优化下载中心\n\n## [1.1.0.1] 2026.03.01\n\n1.修复更新逻辑\n"""

        entries = app_changelog.parse_changelog_entries(text)

        self.assertEqual(len(entries), 2)
        self.assertEqual(entries[0]["version"], "1.2.0.1")
        self.assertEqual(entries[0]["date_display"], "2026-03-24")
        self.assertEqual(entries[0]["change_count"], 2)
        self.assertIn("插件生态", entries[0]["tags"])

    def test_analyze_changelog_text_builds_chart_and_milestones(self):
        text = """# CHANGELOG\n\n## [1.2.0.1] 2026.03.24\n\n1.新增插件市场\n2.优化下载中心\n3.重构更新逻辑\n\n## [1.1.0.1] 2026.03.01\n\n1.修复更新逻辑\n"""

        analysis = app_changelog.analyze_changelog_text(text)

        self.assertEqual(analysis["summary"]["release_count"], 2)
        self.assertTrue(analysis["chart"]["svg"]["points"])
        self.assertIn("M ", analysis["chart"]["svg"]["path"])
        self.assertTrue(analysis["milestones"])
        self.assertTrue(analysis["major_nodes"])
        self.assertTrue(analysis["story"])
        self.assertIn("annotation_label", analysis["milestones"][0])
        self.assertIn("annotation_reason", analysis["milestones"][0])

    def test_changelog_sections_reconstruct_the_previous_page_markdown(self):
        for text in (
            "",
            "No release headings\n\nYet",
            "## First\n\n- One\n\n\n## Second\n- Two\n\n## Third\n- Three",
            "# CHANGELOG\r\n\r\n## First\r\n\r\n- One\r\n\r\n## Second\r\n- Two\r\n\r\n## Third\r\n- Three",
        ):
            preamble, sections = app_changelog.split_changelog_sections(text)
            for page_size in (1, 2, 4):
                for requested_page in (1, 2, 99):
                    with self.subTest(text=text, page_size=page_size, page=requested_page):
                        legacy = app_changelog.paginate_changelog_markdown(text, page=requested_page, page_size=page_size)
                        start = (legacy["page"] - 1) * page_size
                        pieces = sections[start:start + page_size]
                        if preamble and legacy["page"] == 1:
                            pieces.insert(0, preamble)
                        reconstructed = "\n".join(pieces).strip()
                        self.assertEqual(reconstructed + "\n" if reconstructed else "", legacy["markdown"])


if __name__ == "__main__":
    unittest.main()


