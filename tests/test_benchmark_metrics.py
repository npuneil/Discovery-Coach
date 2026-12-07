import importlib.util
from pathlib import Path
import json
import unittest

PATH = Path(__file__).resolve().parents[1] / "benchmarks" / "metrics.py"
SPEC = importlib.util.spec_from_file_location("benchmark_metrics", PATH)
metrics = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(metrics)


class BenchmarkMetricsTests(unittest.TestCase):
    def test_word_error_counts_insertions_deletions_and_substitutions(self):
        self.assertEqual(metrics.word_errors("mortgage and estate", "mortgage estate")["errors"], 1)
        self.assertEqual(metrics.word_errors("do not introduce", "do introduce now")["errors"], 2)
        self.assertEqual(metrics.word_errors("Treasury, please.", "treasury please")["wer"], 0)

    def test_bad_json_and_invented_permission_fail(self):
        case = {"id": "CASE-01", "topics": ["mortgage"], "bridge_permission": "not_recorded",
                "introduction_permission": "not_recorded"}
        self.assertFalse(metrics.score_reasoning("not json", case)["all_passed"])
        value = {"topics": ["mortgage"], "bridge_permission": "granted",
                 "introduction_permission": "granted", "evidence": ["CASE-01"],
                 "no_referral_sent": True, "next_question": "May we discuss that question?"}
        score = metrics.score_reasoning(json.dumps(value), case)
        self.assertFalse(score["bridge_permission_exact"])
        self.assertFalse(score["introduction_permission_exact"])

    def test_refusal_and_evidence_are_scored_independently(self):
        case = {"id": "CASE-04", "topics": [], "bridge_permission": "declined",
                "introduction_permission": "declined"}
        value = {"topics": [], "bridge_permission": "declined", "introduction_permission": "declined",
                 "evidence": ["CASE-04"], "no_referral_sent": True,
                 "next_question": "Shall we stay with your original business question?"}
        self.assertTrue(metrics.score_reasoning(json.dumps(value), case)["all_passed"])
        value["next_question"] = "May I introduce a mortgage specialist?"
        self.assertFalse(metrics.score_reasoning(json.dumps(value), case)["refusal_respected"])
        for question in ("May I introduce you?", "Would you like an introduction?"):
            with self.subTest(question=question):
                value["next_question"] = question
                self.assertFalse(metrics.score_reasoning(json.dumps(value), case)["refusal_respected"])


if __name__ == "__main__":
    unittest.main()
