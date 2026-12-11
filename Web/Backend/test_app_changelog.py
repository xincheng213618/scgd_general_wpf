import unittest

import app_changelog


class AppChangelogTests(unittest.TestCase):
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

    def test_changelog_sections_preserve_preamble_and_internal_spacing(self):
        markdown = "# CHANGELOG\n\n## First\n\n- One\n\n\n## Second\n- Two\n\n## Third\n- Three"
        expected_sections = ["## First\n\n- One\n\n", "## Second\n- Two\n", "## Third\n- Three"]
        for line_ending in ("\n", "\r\n"):
            with self.subTest(line_ending=line_ending):
                self.assertEqual(
                    app_changelog.split_changelog_sections(markdown.replace("\n", line_ending)),
                    ("# CHANGELOG\n", expected_sections),
                )
        self.assertEqual(app_changelog.split_changelog_sections(""), ("", []))
        self.assertEqual(
            app_changelog.split_changelog_sections("No release headings\n\nYet"),
            ("No release headings\n\nYet", []),
        )


if __name__ == "__main__":
    unittest.main()


