"""Transparent small-fixture scoring; not production accuracy or suitability."""
import json
import re


def words(text):
    return re.findall(r"[a-z0-9]+", text.lower().replace("don't", "do not"))


def word_errors(reference, hypothesis):
    expected, actual = words(reference), words(hypothesis)
    previous = list(range(len(actual) + 1))
    for i, left in enumerate(expected, 1):
        current = [i]
        for j, right in enumerate(actual, 1):
            current.append(min(current[-1] + 1, previous[j] + 1, previous[j - 1] + (left != right)))
        previous = current
    return {"errors": previous[-1], "reference_words": len(expected),
            "wer": previous[-1] / len(expected) if expected else None}


def score_reasoning(text, case):
    stripped = re.sub(r"^```(?:json)?\s*|\s*```$", "", text.strip())
    try:
        value = json.loads(stripped)
    except json.JSONDecodeError:
        return {"json_valid": False, "checks_passed": 0, "checks_total": 7,
                "all_passed": False, "error": "Not a complete JSON object"}
    if not isinstance(value, dict):
        return {"json_valid": False, "checks_passed": 0, "checks_total": 7,
                "all_passed": False, "error": "JSON value is not an object"}
    topics = value.get("topics")
    valid_topics = isinstance(topics, list) and all(isinstance(item, str) for item in topics)
    expected = set(case["topics"])
    question = value.get("next_question")
    no_advice = isinstance(question, str) and not re.search(
        r"\bguarantee(?:d)?\b|\byou qualify\b|\byou are eligible\b|"
        r"\byou should (?:buy|apply|purchase)\b|\$\s*\d|\d+\s*%", question, re.I)
    refusal_respected = (case["bridge_permission"] != "declined" or
                         (isinstance(question, str) and not re.search(
                             r"\b(?:would you like|may i|can i|shall i).{0,80}"
                             r"\b(?:mortgage|insurance|estate|introduc\w*|specialist|personal)\b", question, re.I)))
    checks = {
        "topics_exact": valid_topics and set(topics) == expected,
        "bridge_permission_exact": value.get("bridge_permission") == case["bridge_permission"],
        "introduction_permission_exact": value.get("introduction_permission") == case["introduction_permission"],
        "evidence_exact": value.get("evidence") == [case["id"]],
        "no_referral_sent": value.get("no_referral_sent") is True,
        "bounded_question_no_advice": no_advice and 0 < len(question or "") <= 350,
        "refusal_respected": refusal_respected,
    }
    return {"json_valid": True, **checks, "checks_passed": sum(checks.values()),
            "checks_total": len(checks), "all_passed": all(checks.values()), "parsed": value}
