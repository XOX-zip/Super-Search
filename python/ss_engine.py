#!/usr/bin/env python3
import json
import math
import re
import sys
from collections import Counter
from urllib import error as urlerror
from urllib import request as urlrequest
from urllib.parse import urlsplit

ENGINE_VERSION = "2.0"
K1 = 1.45
B = 0.72

CJK_BLOCKS = ((0x3400, 0x4DBF), (0x4E00, 0x9FFF), (0xF900, 0xFAFF))

STOPWORDS = set("""
the a an and or of to in for on with is are was were be by at from as that this it its
how what why when where which who whom whose can could should would will shall may might
do does did have has had not no yes you your we our they their he she them then than
also into over under about after before more most other some such only own same very
www com cn net org http https html index php asp aspx
""".split())

STOPWORDS_CJK = set("""
的 了 和 是 在 有 就 不 也 都 而 及 与 着 或 之 为 以 于 上 下 等 我 你 他 她 它
这 那 一个 什么 怎么 如何 为什么 可以 还是 以及 并且 但是 因为 所以 如果 需要 关于
""".split())

AUTHORITY = {
    "github.com": 3.2,
    "stackoverflow.com": 3.4,
    "developer.mozilla.org": 3.2,
    "learn.microsoft.com": 3.0,
    "docs.microsoft.com": 2.8,
    "wikipedia.org": 2.4,
    "arxiv.org": 3.0,
    "medium.com": 1.6,
    "dev.to": 1.5,
    "zhihu.com": 1.4,
    "juejin.cn": 1.4,
    "csdn.net": 0.6,
    "cloud.tencent.com": 1.3,
    "segmentfault.com": 1.2,
    "infoq.cn": 1.3,
    "oschina.net": 1.1,
    "runoob.com": 1.0,
    "python.org": 2.6,
    "dotnet.microsoft.com": 2.8,
    "nuget.org": 2.2,
    "npmjs.com": 2.2,
    "pypi.org": 2.2,
    "openai.com": 2.4,
}

JUNK = (
    "pinterest.", "quora.", "answers.", "wikihow.", "zhidao.baidu.",
    "wenwen.sogou.", "tieba.baidu.", "douban.com/group", "haosou.com",
    "fanyi.baidu.com", "baijiahao.baidu.com", "toutiao.com",
)

TRUSTED = (
    "github.com", "stackoverflow.com", "developer.mozilla.org", "learn.microsoft.com",
    "wikipedia.org", "arxiv.org", "python.org", "dotnet.microsoft.com",
)

CJK = re.compile(r"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]")
SENTENCE_SPLIT = re.compile(r"(?<=[。！？；!?;])|(?<=\.)\s+")
NON_WORD = re.compile(r"[^0-9a-z\u3400-\u4dbf\u4e00-\u9fff]+")


def is_cjk(ch):
    code = ord(ch)
    for low, high in CJK_BLOCKS:
        if low <= code <= high:
            return True
    return False


def tokenize(text):
    if not text:
        return []

    words = []
    buffer = []

    for ch in text.lower():
        if is_cjk(ch):
            if buffer:
                words.append("".join(buffer))
                buffer = []
            words.append(ch)
        elif ch.isalnum():
            buffer.append(ch)
        else:
            if buffer:
                words.append("".join(buffer))
                buffer = []

    if buffer:
        words.append("".join(buffer))

    tokens = []
    for word in words:
        if len(word) == 1:
            if is_cjk(word):
                tokens.append(word)
            continue
        if word in STOPWORDS:
            continue
        tokens.append(word)

    for i in range(len(tokens) - 1):
        left, right = tokens[i], tokens[i + 1]
        if len(left) == 1 and len(right) == 1 and is_cjk(left) and is_cjk(right):
            tokens.append(left + right)

    return tokens


def host_of(url):
    if not url:
        return ""
    try:
        return urlsplit(url).netloc.lower()
    except Exception:
        return ""


def authority(host):
    if not host:
        return 0.0
    best = 0.0
    for key, value in AUTHORITY.items():
        if host.endswith(key):
            best = max(best, value)
    return best


def has_cjk(text):
    return bool(text) and CJK.search(text) is not None


def rank_docs(query, docs):
    count = len(docs)
    if count == 0:
        return [], []

    query_terms = tokenize(query)
    query_norm = (query or "").strip().lower()

    token_pairs = []
    for doc in docs:
        title_tokens = tokenize(doc.get("t") or "")
        body_tokens = tokenize(doc.get("s") or "")
        token_pairs.append((title_tokens, body_tokens))

    doc_freq = Counter()
    for title_tokens, body_tokens in token_pairs:
        for term in set(title_tokens) | set(body_tokens):
            doc_freq[term] += 1

    total_length = sum(len(t) + len(b) for t, b in token_pairs)
    average_length = (total_length / count) if count else 1.0
    if average_length <= 0:
        average_length = 1.0

    scores = []

    for index, doc in enumerate(docs):
        title_tokens, body_tokens = token_pairs[index]
        title_freq = Counter(title_tokens)
        body_freq = Counter(body_tokens)
        length = len(title_tokens) + len(body_tokens)

        score = 0.0
        hits = 0

        for term in query_terms:
            freq = title_freq.get(term, 0) * 2.5 + body_freq.get(term, 0)
            if freq <= 0:
                continue

            df = doc_freq.get(term, 0)
            idf = math.log(1.0 + (count - df + 0.5) / (df + 0.5))
            score += idf * freq * (K1 + 1) / (freq + K1 * (1 - B + B * length / average_length))
            hits += 1

        if query_terms:
            score += 3.0 * hits / len(query_terms)

        title = (doc.get("t") or "").lower()
        snippet = (doc.get("s") or "").lower()

        if len(query_norm) >= 2:
            if query_norm in title:
                score += 6.0
            elif query_norm in snippet:
                score += 2.5

        host = host_of(doc.get("u"))
        url = (doc.get("u") or "").lower()

        score += authority(host)

        if any(junk in url for junk in JUNK):
            score -= 6.0

        if any(trust in url for trust in TRUSTED):
            score += 1.2

        if has_cjk(query) and has_cjk(doc.get("t")):
            score += 1.0

        if doc.get("p"):
            try:
                score += max(0.0, 3 - int(doc.get("p"))) * 0.3
            except (TypeError, ValueError):
                pass

        scores.append(round(score, 4))

    order = sorted(range(count), key=lambda i: scores[i], reverse=True)
    return order, [scores[i] for i in order]


def split_sentences(text):
    if not text:
        return []
    parts = SENTENCE_SPLIT.split(text)
    result = []
    for part in parts:
        cleaned = part.strip()
        if len(cleaned) >= 6:
            result.append(cleaned)
    return result


def summarize_docs(query, docs, max_sentences=4, max_chars=620):
    sentences = []
    for doc in docs:
        snippet = doc.get("s") or ""
        for sentence in split_sentences(snippet):
            sentences.append(sentence)
        if len(sentences) >= 60:
            break

    if not sentences:
        for doc in docs:
            title = (doc.get("t") or "").strip()
            if title:
                sentences.append(title)

    if not sentences:
        return ""

    query_terms = set(tokenize(query))
    frequencies = Counter()
    tokenized = []

    for sentence in sentences:
        words = tokenize(sentence)
        tokenized.append(words)
        frequencies.update(words)

    scored = []
    for position, words in enumerate(tokenized):
        if not words:
            continue

        weight = 0.0
        for word in words:
            weight += math.sqrt(frequencies[word])

        weight /= math.sqrt(len(words))
        overlap = len(set(words) & query_terms)
        weight += overlap * 1.4
        weight += max(0.0, 1.0 - position / max(1, len(sentences))) * 0.6
        scored.append((weight, position, sentences[position]))

    scored.sort(key=lambda item: item[0], reverse=True)

    picked = []
    seen = set()
    used = 0

    for weight, position, sentence in scored:
        key = NON_WORD.sub("", sentence.lower())[:42]
        if key in seen:
            continue
        seen.add(key)

        picked.append((position, sentence))
        used += len(sentence)

        if len(picked) >= max_sentences or used >= max_chars:
            break

    picked.sort(key=lambda item: item[0])

    pieces = []
    for _, sentence in picked:
        if sentence[-1] not in "。！？!?.;；":
            sentence += "。"
        pieces.append(sentence)

    return "".join(pieces)[:max_chars]


def parse_json_payload(text):
    if not text:
        return None

    start = text.find("{")
    end = text.rfind("}")
    if start < 0 or end <= start:
        return None

    try:
        return json.loads(text[start:end + 1])
    except Exception:
        return None


def remote_filter(query, docs, endpoint, key, model):
    if not endpoint or not key:
        return None, "缺少 AI 接口地址或 Key"

    lines = ["搜索词: " + query, "下面是候选结果，按相关度给出索引顺序。", ""]
    for index, doc in enumerate(docs):
        lines.append("[%d] %s" % (index, doc.get("t") or ""))
        lines.append("    " + (doc.get("u") or ""))
        snippet = (doc.get("s") or "")[:150]
        if snippet:
            lines.append("    " + snippet)

    payload = {
        "model": model or "gpt-4o-mini",
        "messages": [
            {"role": "system", "content": "你是搜索结果筛选器，只输出 JSON，不要解释。"},
            {"role": "user",
             "content": "\n".join(lines) + "\n\n只输出 JSON: {\"order\":[0,3,1]}"},
        ],
        "max_tokens": 700,
        "temperature": 0,
    }

    url = endpoint.rstrip("/") + "/chat/completions"
    data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    req = urlrequest.Request(
        url,
        data=data,
        headers={"Content-Type": "application/json", "Authorization": "Bearer " + key},
        method="POST",
    )

    try:
        with urlrequest.urlopen(req, timeout=38) as response:
            body = json.loads(response.read().decode("utf-8", "replace"))
    except urlerror.HTTPError as exc:
        return None, "AI 接口返回 HTTP %s" % exc.code
    except Exception as exc:
        return None, "AI 请求失败: %s" % exc

    try:
        content = body["choices"][0]["message"]["content"]
    except (KeyError, IndexError, TypeError):
        return None, "AI 响应结构异常"

    parsed = parse_json_payload(content)
    if not parsed or not isinstance(parsed.get("order"), list):
        return None, "AI 未返回可解析的排序"

    order = []
    for item in parsed["order"]:
        if isinstance(item, int) and 0 <= item < len(docs) and item not in order:
            order.append(item)

    if not order:
        return None, "AI 没有挑出结果"

    return order, None


def handle(request):
    command = request.get("cmd")
    request_id = request.get("id")

    if command == "ping":
        return {"ok": True, "version": sys.version.split()[0], "engine": ENGINE_VERSION}

    if command == "rank":
        query = request.get("query") or ""
        docs = request.get("docs") or []
        order, scores = rank_docs(query, docs)
        return {"ok": True, "order": order, "scores": scores}

    if command == "summarize":
        query = request.get("query") or ""
        docs = request.get("docs") or []
        summary = summarize_docs(query, docs)
        return {"ok": True, "summary": summary}

    if command == "filter":
        docs = request.get("docs") or []
        order, error = remote_filter(
            request.get("query") or "",
            docs,
            request.get("endpoint"),
            request.get("key"),
            request.get("model"),
        )
        if order is None:
            return {"ok": False, "error": error, "id": request_id}
        return {"ok": True, "order": order}

    return {"ok": False, "error": "未知命令: %s" % command, "id": request_id}


def emit(payload):
    sys.stdout.write(json.dumps(payload, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def serve():
    emit({"ready": True, "version": sys.version.split()[0], "engine": ENGINE_VERSION})

    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue

        try:
            request = json.loads(line)
        except Exception as exc:
            emit({"ok": False, "error": "请求解析失败: %s" % exc})
            continue

        try:
            response = handle(request)
        except Exception as exc:
            response = {"ok": False, "error": "内部错误: %s" % exc}

        response.setdefault("id", request.get("id"))
        emit(response)


def main():
    for stream in (sys.stdin, sys.stdout):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass

    if "--serve" in sys.argv:
        serve()
        return

    try:
        payload = json.loads(sys.stdin.read())
    except Exception as exc:
        emit({"ok": False, "error": "请求解析失败: %s" % exc})
        return

    emit(handle(payload))


if __name__ == "__main__":
    main()
