from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src" / "TorahDlApi"))

import resolver  # noqa: E402


class ResolverTests(unittest.TestCase):
    def test_reviewed_minchas_asher_mapping_resolves_without_network(self) -> None:
        source_url, expected_media_url = next(iter(resolver.REVIEWED_MEDIA_MAPPINGS.items()))

        with patch.object(resolver, "extract") as extract:
            result = resolver.resolve_url(source_url)

        self.assertEqual(expected_media_url, result["download_url"])
        self.assertEqual("reviewed-mapping", result["resolver"])
        extract.assert_not_called()

    def test_confirmed_non_audio_exclusion_is_exact(self) -> None:
        result = resolver.resolve_url("https://traditiononline.org/reconceiving-conceptualism/")

        self.assertEqual(resolver.REASON_CONFIRMED_NON_AUDIO, result["reason_code"])
        self.assertNotIn("download_url", result)

    def test_choose_media_url_prefers_audio_over_video(self) -> None:
        media_url = resolver.choose_media_url([
            "https://example.test/lecture.mp4",
            "https://example.test/lecture.mp3",
        ])

        self.assertEqual("https://example.test/lecture.mp3", media_url)

    def test_choose_media_url_keeps_download_preference_within_audio(self) -> None:
        media_url = resolver.choose_media_url([
            "https://example.test/preview.mp3",
            "https://example.test/mf/download/lecture.mp3",
            "https://example.test/mf/download/lecture.mp4",
        ])

        self.assertEqual("https://example.test/mf/download/lecture.mp3", media_url)

    def test_choose_media_url_keeps_preference_for_audio_without_player_query(self) -> None:
        media_url = resolver.choose_media_url([
            "https://example.test/lecture.mp3?_=1",
            "https://example.test/lecture.mp3",
        ])

        self.assertEqual("https://example.test/lecture.mp3", media_url)

    @patch.object(resolver.requests, "get")
    def test_spreaker_iframe_resolves_to_stable_publisher_endpoint(self, get: Mock) -> None:
        page_response = Mock(
            headers={"content-type": "text/html"},
            text=(
                '<iframe src="https://widget.spreaker.com/player?episode_id=72546049'
                '&amp;theme=dark"></iframe>'
            ),
        )
        page_response.raise_for_status.return_value = None
        api_response = Mock()
        api_response.raise_for_status.return_value = None
        api_response.json.return_value = {
            "response": {
                "episode": {
                    "title": "Finance Debate",
                    "download_url": "https://api.spreaker.com/v2/episodes/72546049/download.mp3",
                }
            }
        }
        get.side_effect = [page_response, api_response]

        result = resolver.resolve_with_embedded_media("https://18forty.org/podcast/finance-debate/")

        self.assertEqual("https://api.spreaker.com/v2/episodes/72546049/download.mp3", result["download_url"])
        self.assertEqual("Finance Debate", result["title"])

    @patch.object(resolver.requests, "get")
    @patch.object(resolver, "extract", side_effect=RuntimeError("No matching media URL"))
    def test_legacy_yutorah_audio_survives_modern_page_access_block(self, extract: Mock, get: Mock) -> None:
        legacy_media_url = "https://download.yutorah.org/2008/lecture with spaces.MP3"
        blocked_page = Mock()
        blocked_page.raise_for_status.side_effect = resolver.requests.HTTPError("HTTP 403")
        classic_page = Mock(
            text=f'<title>YUTorah Online - Example</title><a href="{legacy_media_url}">Download</a>',
        )
        classic_page.raise_for_status.return_value = None
        get.side_effect = lambda url, **_: classic_page if url.startswith("https://classic.yutorah.org/") else blocked_page

        with patch.object(resolver, "resolve_with_yt_dlp", return_value=None):
            result = resolver.resolve_url("https://www.yutorah.org/lectures/725657")

        self.assertEqual("https://download.yutorah.org/2008/lecture%20with%20spaces.MP3", result["download_url"])

    @patch.object(resolver.requests, "get")
    def test_new_yutorah_link_resolves_from_the_publisher_player(self, get: Mock) -> None:
        lecture_id = "1192737"
        source = f"https://www.yutorah.org/lectures/new/{lecture_id}/"
        player = f"https://classic.yutorah.org/lectures/lecture_iframe.cfm/{lecture_id}"
        media = f"https://download.yutorah.org/2026/4505/{lecture_id}/{lecture_id}.mp3"
        get.return_value = Mock(text=f'<audio src="{media}"></audio>')

        with patch.object(resolver, "resolve_with_yt_dlp", return_value=None):
            result = resolver.resolve_url(source)

        self.assertEqual(source, result["url"])
        self.assertEqual(media, result.get("download_url"))
        self.assertEqual([player], [call.args[0] for call in get.call_args_list])

    @patch.object(resolver.requests, "get")
    def test_yutorah_youtube_embed_is_access_blocked_not_fabricated_mp4(self, get: Mock) -> None:
        response = Mock(
            text='<iframe src="//www.youtube.com/embed/_JytEaeRgcw?feature=oembed"></iframe>',
        )
        response.raise_for_status.return_value = None
        get.return_value = response

        with self.assertRaisesRegex(resolver.ResolutionFailure, "_JytEaeRgcw") as context:
            resolver.resolve_yutorah_media("https://www.yutorah.org/lectures/1185079")

        self.assertEqual(resolver.REASON_ACCESS_BLOCKED, context.exception.reason_code)

    def test_failure_reason_prioritizes_access_blocked(self) -> None:
        reason_code = resolver.choose_reason_code([
            resolver.REASON_NO_MEDIA_FOUND,
            resolver.REASON_ACCESS_BLOCKED,
            resolver.REASON_RESOLVER_ERROR,
        ])

        self.assertEqual(resolver.REASON_ACCESS_BLOCKED, reason_code)

    @patch.object(resolver, "extract")
    def test_torahanytime_result_restores_query_ampersands_and_drops_honorific_title(self, extract: Mock) -> None:
        # torah-dl strips backslashes from the page JSON, turning "\u0026" into "u0026".
        extract.return_value = Mock(
            download_url=(
                "https://proxier.torahanytime.com/abc/def.mp3"
                "?has_women=0u0026lecture_id=493497u0026speaker_id=164"
            ),
            title="Rabbi",
            file_format="audio/mp3",
            file_name="def.mp3",
        )

        result = resolver.resolve_with_torah_dl("https://www.torahanytime.com/lectures/493497")

        self.assertEqual(
            "https://proxier.torahanytime.com/abc/def.mp3?has_women=0&lecture_id=493497&speaker_id=164",
            result["download_url"],
        )
        self.assertIsNone(result["title"])

    def test_direct_youtube_is_not_published_as_transient_enclosure(self) -> None:
        result = resolver.resolve_url("https://www.youtube.com/watch?v=teew7qIflao")

        self.assertEqual(resolver.REASON_ACCESS_BLOCKED, result["reason_code"])
        self.assertNotIn("download_url", result)


if __name__ == "__main__":
    unittest.main()
