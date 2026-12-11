import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

from services import update_ip_location


class UpdateIpLocationTests(unittest.TestCase):
    def setUp(self):
        update_ip_location._database_index.cache_clear()
        update_ip_location._lookup_public_ip.cache_clear()
        self.addCleanup(update_ip_location._database_index.cache_clear)
        self.addCleanup(update_ip_location._lookup_public_ip.cache_clear)

    def test_reads_saved_resources_once_for_a_repeated_public_source(self):
        util = SimpleNamespace(IPv4=4, verify_from_file=Mock(), load_vector_index_from_file=Mock(return_value=b"index"))
        reader = Mock()
        reader.search.return_value = "中国|北京市|北京市|电信|CN"
        searcher = SimpleNamespace(new_with_vector_index=Mock(return_value=reader))
        with patch.dict(sys.modules, {"ip2region": SimpleNamespace(util=util, searcher=searcher)}):
            self.assertEqual(update_ip_location.lookup_update_ip_location("8.8.8.8"), "中国 北京市 · 电信")
            self.assertEqual(update_ip_location.lookup_update_ip_location("::ffff:8.8.8.8"), "中国 北京市 · 电信")

        path = str(update_ip_location._DATA_DIRECTORY / "ip2region_v4.xdb")
        util.verify_from_file.assert_called_once_with(path)
        searcher.new_with_vector_index.assert_called_once_with(4, path, b"index")
        reader.search.assert_called_once_with("8.8.8.8")
        reader.close.assert_called_once_with()

    def test_non_public_addresses_do_not_open_the_database(self):
        with patch.object(update_ip_location, "_database_index") as index:
            for address in (None, "not-an-ip", "127.0.0.1", "192.168.1.5", "::1", "fd00::1", "ff02::1"):
                with self.subTest(address=address):
                    self.assertIsNone(update_ip_location.lookup_update_ip_location(address))
            index.assert_not_called()

    def test_missing_data_keeps_a_raw_ip_usable(self):
        util = SimpleNamespace(verify_from_file=Mock(side_effect=FileNotFoundError))
        with (
            patch.object(update_ip_location, "_DATA_DIRECTORY", Path("missing-geoip")),
            patch.dict(sys.modules, {"ip2region": SimpleNamespace(util=util)}),
            self.assertLogs(update_ip_location.__name__, "WARNING"),
        ):
            self.assertIsNone(update_ip_location.lookup_update_ip_location("8.8.8.8"))
            self.assertIsNone(update_ip_location.lookup_update_ip_location("8.8.4.4"))
        util.verify_from_file.assert_called_once_with(str(Path("missing-geoip") / "ip2region_v4.xdb"))
