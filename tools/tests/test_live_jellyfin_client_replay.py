#!/usr/bin/env python3
"""Offline checks for the comparison behind live_jellyfin_client_replay.py."""

import json
import unittest

from live_jellyfin_client_replay import Reply, Side, Step, compare


def step(body, status=200, **headers):
    return Step("rows", Reply(status, headers, json.dumps(body).encode(), 0.0), "json", "GET /Items")


class ClientReplayTests(unittest.TestCase):
    def setUp(self):
        self.one = Side("https://jellyfin.example.com", "direct", "Test", "one")
        self.two = Side("https://allstarr.example.com", "proxied", "Test", "two")

    def compare(self, direct, proxied):
        return compare(direct, proxied, self.one, self.two)

    def test_service_rows_are_set_aside_and_library_rows_must_match(self):
        library = {"Id": "a", "Name": "Song", "Type": "Audio"}
        notes, added = self.compare(
            step({"Items": [library], "TotalRecordCount": 1}),
            step({"Items": [library, {"Id": "ext-deezer-song-1", "Name": "Other"}], "TotalRecordCount": 2}))
        self.assertEqual(notes, [])
        self.assertEqual(len(added), 1)

    def test_changed_type_missing_field_and_status_are_reported(self):
        notes, _ = self.compare(step({"Items": [{"Id": "a", "Size": 1, "Name": "x"}]}),
                                step({"Items": [{"Id": "a", "Size": "1"}]}))
        self.assertTrue(any("Size" in note for note in notes))
        self.assertTrue(any("Name" in note and "missing" in note for note in notes))
        self.assertIn("status 404 -> 403", self.compare(step({}, 404), step({}, 403))[0])

    def test_two_refusals_compare_by_status_only(self):
        self.assertEqual(self.compare(step({"error": "a"}, 404), step("b", 404))[0], [])


if __name__ == "__main__":
    unittest.main()
