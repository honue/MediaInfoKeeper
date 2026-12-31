import unittest

from classifier import Line, UNKNOWN, classify_lines, classify_text, extract_title_text


class ClassifierTests(unittest.TestCase):
    def test_chinese_scripts_require_distinguishing_characters(self):
        for title, expected in (
            ("龙门飞甲", "zh-Hans"), ("龍門飛甲", "zh-Hant"),
            ("龍门飛甲", "unknown"), ("和平之光", "unknown"),
        ):
            with self.subTest(title=title):
                self.assertEqual(classify_text(title, 0.99, "zh")[0], expected)

    def test_single_character_evidence_depends_on_language_hint(self):
        self.assertEqual(classify_text("新世界龙", 0.99, "zh")[0], "zh-Hans")
        self.assertEqual(classify_text("新世界龙", 0.99, ""), UNKNOWN)
        self.assertEqual(classify_text("龍門飛甲", 0.99, "ja"), UNKNOWN)

    def test_scripts_and_bilingual_titles(self):
        self.assertEqual(classify_text("ぼくらの世界", 0.99, "zh")[0], "ja")
        self.assertEqual(classify_text("우리 세계", 0.99, "")[0], "ko")
        self.assertEqual(classify_text("Beyond", 0.99, "en")[0], "latin")
        self.assertEqual(classify_text("龍門飛甲 Beyond", 0.99, "zh")[0], "zh-Hant")

    def test_small_visible_han_line_wins_over_large_foreign_title(self):
        foreign = Line("FROM", 0.99, 0.075, 0.28, 0.5, 0.55)
        chinese = Line("梦魇绝镇", 0.95, 0.045, 0.25, 0.5, 0.62)
        self.assertEqual(classify_lines([foreign, chinese], "zh-CN", 0.70)[0], "zh-Hans")
        self.assertEqual(extract_title_text([foreign, chinese]), "FROM 梦魇绝镇")

        korean = Line("머니게임", 0.99, 0.075, 0.32, 0.5, 0.55)
        self.assertEqual(classify_lines([korean, chinese], "zh-CN", 0.70)[0], "zh-Hans")

        traditional = Line("夢魘絕鎮", 0.95, 0.045, 0.25, 0.5, 0.62)
        self.assertEqual(classify_lines([foreign, traditional], "zh-CN", 0.70)[0], "zh-Hant")

    def test_too_small_or_distant_han_line_is_ignored(self):
        foreign = Line("FROM", 0.99, 0.075, 0.28, 0.5, 0.55)
        tiny = Line("梦魇绝镇", 0.95, 0.025, 0.15, 0.5, 0.62)
        credits = Line("梦魇绝镇", 0.95, 0.045, 0.25, 0.5, 0.90)
        self.assertEqual(classify_lines([foreign, tiny], "zh-CN", 0.70)[0], "latin")
        self.assertEqual(classify_lines([foreign, credits], "zh-CN", 0.70)[0], "latin")

    def test_conflicting_simplified_and_traditional_titles_stay_unknown(self):
        simplified = Line("梦魇绝镇", 0.95, 0.045, 0.25, 0.5, 0.62)
        traditional = Line("夢魘絕鎮", 0.95, 0.045, 0.25, 0.5, 0.62)
        self.assertEqual(classify_lines([simplified, traditional], "zh", 0.70), UNKNOWN)

    def test_main_title_ignores_small_credits_and_obeys_threshold(self):
        title = Line("龙门飞甲", 0.76, 0.12, 0.62, 0.5, 0.58)
        credits = Line("傳統電影製作", 0.99, 0.03, 0.35, 0.5, 0.96)
        lines = [credits, title]
        self.assertEqual(classify_lines(lines, "zh-CN", 0.70)[0], "zh-Hans")
        self.assertEqual(classify_lines(lines, "zh-CN", 0.80), UNKNOWN)

    def test_similarly_prominent_conflicting_lines_are_unknown(self):
        lines = [Line(title, 0.99, 0.13, 0.6, 0.5, y) for title, y in
                 [("龙门飞甲", 0.5), ("龍門飛甲", 0.65)]]
        self.assertEqual(classify_lines(lines, "zh", 0.70), UNKNOWN)

    def test_textless_requires_empty_detections_and_no_language_tag(self):
        self.assertEqual(classify_lines([], "", 0.70)[0], "textless")
        self.assertEqual(classify_lines([], "zh", 0.70), UNKNOWN)
        self.assertEqual(classify_lines([Line("?", 0.50, 0.12, 0.2, 0.5, 0.5)], "", 0.70), UNKNOWN)

    def test_extract_title_text_keeps_low_confidence_title_for_metadata_match(self):
        title = Line("我的有罪之人", 0.55, 0.12, 0.62, 0.5, 0.58)
        credits = Line("傳統電影製作", 0.99, 0.03, 0.35, 0.5, 0.96)
        self.assertEqual(extract_title_text([credits, title]), "我的有罪之人")
        self.assertEqual(extract_title_text([]), "")
