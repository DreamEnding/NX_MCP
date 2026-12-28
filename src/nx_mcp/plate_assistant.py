"""Process one turn of a rectangular plate draft. No NX access."""

import json
import re
import sys
from decimal import Decimal
from typing import Any
from urllib.error import HTTPError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener

FIELDS = ("length", "width", "thickness")
HOLES = ("diameter", "margin")
TEST_EN = "Create a rectangular plate 100 mm long, 60 mm wide and 20 mm thick."
TEST = "创建长 100 mm、宽 60 mm、厚 20 mm 的矩形底板。"
SYSTEM = """Extract only a single rectangular plate, centered on XY, extruded along +Z.
Use millimeters. Bare dimensions mean mm, in length (X), width (Y), thickness (Z) order.
Return only dimensions specified or changed by the latest request. Use null for
unchanged, missing or ambiguous fields. Never guess. If the user answers a
question with a single value and only one draft dimension is missing, fill it.
Use the current draft for relative changes. The user may revise this draft.
Optional: exactly four identical plain through holes, one per corner. Set four_holes
true to add them, false to remove them, null for no change. Use diameter in mm
and margin from each center to both adjacent edges. Never infer a drill diameter
from a screw size. Set unknown dimensions to null. When the draft includes hole
fields, even blank, the four holes are enabled. Reject other hole patterns,
threads, counterbores, blind holes and unequal margins with supported=false.
If the request includes unsupported work such as chamfers, offsets, multiple
parts, editing an existing NX model, saving or commands, set supported=false.
Only call propose_plate."""
TOOL = {
    "type": "function",
    "function": {
        "name": "propose_plate",
        "description": "Propose dimensions for human review. Does not execute any CAD operation.",
        "parameters": {
            "type": "object",
            "properties": {
                "supported": {"type": "boolean"},
                "four_holes": {"type": ["boolean", "null"]},
                **{field: {"type": ["number", "null"]} for field in FIELDS + HOLES},
            },
            "required": ["supported", *FIELDS, "four_holes", *HOLES],
            "additionalProperties": False,
        },
    },
}


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args: Any, **kwargs: Any) -> None:
        return None


def endpoint(base: str) -> str:
    url = urlsplit(base)
    local = url.hostname in {"127.0.0.1", "localhost", "::1"}
    if (
        not url.hostname
        or url.username is not None
        or url.query
        or url.fragment
        or "\\" in base
        or any(c.isspace() for c in base)
        or not (url.scheme == "https" or (local and url.scheme == "http"))
    ):
        raise ValueError("invalid endpoint")
    return base.rstrip("/") + "/chat/completions"


def parse(response: dict[str, Any], draft: dict[str, str] | None = None) -> dict[str, str]:
    choice = response["choices"][0]
    if choice.get("finish_reason") not in (None, "tool_calls", "stop"):
        raise ValueError("incomplete response")
    calls = choice["message"]["tool_calls"]
    if len(calls) != 1 or calls[0]["type"] != "function":
        raise ValueError("expected one proposal")
    function = calls[0]["function"]
    if function["name"] != "propose_plate":
        raise ValueError("unexpected tool")
    data = json.loads(function["arguments"], parse_float=Decimal)
    if (
        not isinstance(data, dict)
        or set(data) not in ({"supported", *FIELDS}, {"supported", *FIELDS, "four_holes", *HOLES})
        or data["supported"] is not True
    ):
        raise ValueError("unsupported request")
    flag = data.get("four_holes")
    if flag is not None and not isinstance(flag, bool):
        raise ValueError("invalid hole mode")
    previous = draft or {}
    enabled = flag if flag is not None else "diameter" in previous
    if not enabled and any(data.get(k) is not None for k in HOLES):
        raise ValueError("unexpected hole dimensions")
    fields = FIELDS + HOLES if enabled else FIELDS
    result = {}
    for field in fields:
        value = data.get(field)
        if value is None:
            result[field] = ""
            continue
        if type(value) not in (int, Decimal) or not 0 < value < 10**16 or value < Decimal("1e-14"):
            raise ValueError("invalid dimension")
        text = format(Decimal(value), "f")
        if "." in text:
            text = text.rstrip("0").rstrip(".")
        if len(text) > 16:
            raise ValueError("dimension exceeds input precision")
        result[field] = text
    if not any(result.values()) and (flag is None or not enabled and "diameter" not in previous):
        raise ValueError("no dimensions")
    return {field: result[field] or previous.get(field, "") for field in fields}


def review_sources(prompt: str, result: dict[str, str], previous: dict[str, str]) -> dict[str, str]:
    """Only attribute explicit, independently converted field/value pairs."""
    labels = {
        "length": "长度?|length",
        "width": "宽度?|width",
        "thickness": "厚度?|thickness",
        "diameter": "孔径|直径|diameter|Ø",
        "margin": "孔心边距|边距|margin",
    }
    factors = {
        "mm": "1",
        "毫米": "1",
        "cm": "10",
        "厘米": "10",
        "inch": "25.4",
        "in": "25.4",
        "英寸": "25.4",
    }
    sources = {}
    for field, value in result.items():
        if not value:
            continue
        if value == previous.get(field):
            sources[field] = "unchanged"
            continue
        sources[field] = "proposal"
        pattern = (
            rf"(?:^|[\s,，;；])(?:{labels[field]})\s*[:：=]?\s*"
            rf"([0-9]{{1,16}}(?:\.[0-9]{{1,14}})?)\s*({'|'.join(factors)})"
            r"(?=\s*(?:$|[,，;；。]))"
        )
        pairs = re.findall(pattern, prompt, re.IGNORECASE)
        if len(pairs) == 1:
            number, unit = pairs[0]
            factor = factors[unit.lower()]
            if Decimal(number) * Decimal(factor) == Decimal(value):
                suffix = "" if factor == "1" else f" → {value} mm"
                sources[field] = f"{number} {unit}{suffix}"
    return sources


def propose(
    base: str,
    model: str,
    key: str,
    prompt: str,
    test: bool = False,
    draft: dict[str, str] | None = None,
    language: str = "zh",
) -> dict[str, str]:
    url = endpoint(base)
    if not model.strip() or (not test and not prompt.strip()) or len(prompt) > 2000:
        raise ValueError("missing model or prompt")
    if test:
        draft = None
        prompt = TEST_EN if language == "en" else TEST
    instruction = SYSTEM
    if draft is not None:
        if not isinstance(draft, dict) or set(draft) not in (set(FIELDS), set(FIELDS + HOLES)):
            raise ValueError("invalid draft")
        for value in draft.values():
            if not isinstance(value, str) or (
                value
                and (
                    len(value) > 16
                    or not re.fullmatch(r"[0-9]+(?:\.[0-9]+)?", value)
                    or Decimal(value) <= 0
                )
            ):
                raise ValueError("invalid draft dimension")
        instruction += "\nCurrent draft in mm (empty means missing): " + json.dumps(draft)
    payload = {
        "model": model,
        "messages": [
            {"role": "system", "content": instruction},
            {"role": "user", "content": prompt},
        ],
        "tools": [TOOL],
        "tool_choice": {"type": "function", "function": {"name": "propose_plate"}},
    }
    headers = {"Content-Type": "application/json"}
    if key:
        headers["Authorization"] = "Bearer " + key
    request = Request(url, data=json.dumps(payload).encode(), headers=headers)
    local = urlsplit(url).hostname in {"127.0.0.1", "localhost", "::1"}
    opener = build_opener(ProxyHandler({}) if local else ProxyHandler(), NoRedirect())
    with opener.open(request, timeout=30) as stream:
        raw = stream.read(65537)
        if len(raw) > 65536:
            raise ValueError("response too large")
    result = parse(json.loads(raw), draft)
    if test and result != {"length": "100", "width": "60", "thickness": "20"}:
        raise ValueError("test dimensions did not match")
    return result


def main() -> None:
    english = False
    try:
        request = json.load(sys.stdin)
        english = request.get("language") == "en"
        result: dict[str, Any] = dict(propose(**request))
        if not request.get("test"):
            previous = request.get("draft") or {}
            result["sources"] = review_sources(request["prompt"], result, previous)
            if "diameter" in previous and "diameter" not in result:
                result["removed_holes"] = True
    except HTTPError as error:
        result = {
            "error": f"HTTP {error.code}. Check the URL, model and API key."
            if english
            else f"模型服务返回 HTTP {error.code}，请检查地址、模型和密钥。"
        }
    except OSError:
        result = {
            "error": "Connection failed or timed out. Check the service and proxy."
            if english
            else "连接失败或超时，请检查模型服务和代理。"
        }
    except Exception:
        result = {
            "error": (
                "Cannot extract dimensions. Check the URL, tool support and request. "
                "Only rectangular plates with optional symmetric corner holes are supported."
            )
            if english
            else "无法提取，请检查地址、工具调用支持和需求。仅支持矩形底板和四角等距通孔。"
        }
    print(json.dumps(result))


if __name__ == "__main__":
    main()
