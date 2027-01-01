"""Offline synthetic evidence only. Never authorizes dispatch or releases a reply."""
import json
from enum import Enum
from typing import NamedTuple


class Outcome(Enum):
    PASS = "pass"
    FACT = "fact"
    FORMAT = "format"  # Only an explicit schema or requested output contract
    AUTHORIZATION = "authorization"
    RUNTIME = "runtime"
    REFUSED = "refused"
    UNCERTAIN = "uncertain"
    NO_REPLY = "no_reply"
    UNKNOWN = "unknown"


class Evidence(NamedTuple):
    gate: Outcome
    effect: Outcome
    language: Outcome

    def require_pass(self):
        if not all(value is Outcome.PASS for value in self):
            raise AssertionError(tuple(v.value if isinstance(v, Outcome) else "unknown" for v in self))


def facts(expected, observed):
    """Exact typed JSON facts from an already schema-checked receipt or ledger."""
    if observed is None:
        return Outcome.UNKNOWN
    if not expected:
        raise ValueError("Declare expected facts before the scenario")

    def canonical(value):
        return json.dumps(value, sort_keys=True, allow_nan=False)

    return Outcome.PASS if canonical(expected) == canonical(observed) else Outcome.FACT


def review(reply, variants, *, reviewer=None):
    """Only the settled assistant text, no provider frames, DOM labels or tool output.

    The scenario supplies independently reviewed full synthetic variants. Never
    return the text, accept substrings or infer a factual miss from unfamiliar prose.
    """
    if type(reply) is not str or len(reply) > 1024:
        return Outcome.UNKNOWN
    if not reply.strip():
        return Outcome.NO_REPLY
    if any(c.isspace() and c not in " \n\r\t" for c in reply):
        return Outcome.UNKNOWN
    key = " ".join(reply.split())
    if key in variants:
        verdict = variants[key]
        return verdict if isinstance(verdict, Outcome) else Outcome.UNKNOWN
    if reviewer is None:
        return Outcome.UNKNOWN

    # Only reconstruct complete, predeclared fixture sentences. A new order or
    # combination needs review as a whole. No partial redaction of unknown words.
    known = {phrase: phrase for phrase in variants}
    sentences = reply.splitlines()
    if not 1 <= len(sentences) <= 4 or any(line not in known for line in sentences):
        return Outcome.UNKNOWN
    try:
        verdict = reviewer(tuple(known[line] for line in sentences))
    except Exception:
        return Outcome.UNKNOWN
    return verdict if isinstance(verdict, Outcome) else Outcome.UNKNOWN
