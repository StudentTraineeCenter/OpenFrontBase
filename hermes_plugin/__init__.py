"""
OpenFrontBase Telemetry Plugin for Hermes Agent (Nous Research)
Exposes real-time agent lifecycle state, tool calls, token generation speed,
memory usage (including local LLM process/VRAM memory), and context window (used / max).
"""

from __future__ import annotations

import json
import logging
import os
import re
import sys
import tempfile
import threading
import time
import urllib.request
from typing import Any, Dict, Optional, Tuple

logger = logging.getLogger("hermes.plugins.openfront")

try:
    import psutil
except ImportError:
    psutil = None

_NO_PROXY_OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def _build_status_files() -> list[str]:
    files: list[str] = []
    env_file = os.environ.get("HERMES_STATUS_FILE", "").strip()
    if env_file:
        files.append(env_file)
    files.append(os.path.join(tempfile.gettempdir(), "hermes_status.json"))
    files.append(os.path.expanduser("~/.hermes/status.json"))
    if sys.platform.startswith("win"):
        local_appdata = os.environ.get("LOCALAPPDATA", "").strip()
        if local_appdata:
            files.append(os.path.join(local_appdata, "hermes", "status.json"))
    else:
        files.append("/tmp/hermes_status.json")
    # Deduplikace při zachování pořadí
    seen: set[str] = set()
    unique: list[str] = []
    for path in files:
        norm = os.path.normcase(os.path.abspath(path))
        if norm not in seen:
            seen.add(norm)
            unique.append(path)
    return unique


STATUS_FILES = _build_status_files()
HTTP_ENDPOINT = "http://127.0.0.1:28888/"

_lock = threading.Lock()
_emit_lock = threading.Lock()
_state: dict[str, Any] = {
    "active": True,
    "name": "Hermes Agent",
    "status": "Idle",
    "tool": "-",
    "tok_s": 0.0,
    "mem_mb": 0,
    "ctx": "-"
}

_turn_active: bool = False
_turn_start_time: float = 0.0
_turn_committed_tokens: int = 0
_current_iter_stream_tokens: int = 0
_last_stream_emit: float = 0.0
_bg_thread_started: bool = False

_runtime_max_context: int = 0
_fallback_max_context: int = 0
_cached_used_tokens: int = 0
_discovered_llm_mem_mb: int = 0


def _format_context_window(used_tokens: int, max_tokens: int) -> str:
    """Formátuje zobrazení kontextového okna vždy jako: využitý / maximální."""
    def _fmt_used(v: int) -> str:
        if v >= 1_000_000:
            val = v / 1_000_000
            return f"{val:.1f}M" if val % 1 != 0 else f"{int(val)}M"
        if v >= 1_000:
            val = v / 1_000
            return f"{val:.1f}K" if val % 1 != 0 else f"{int(val)}K"
        return str(v)

    def _fmt_max(v: int) -> str:
        if v >= 1_048_576 and v % 1_048_576 == 0:
            return f"{v // 1_048_576}M"
        if v >= 1_024 and v % 1_024 == 0:
            return f"{v // 1_024}K"
        return _fmt_used(v)

    if max_tokens > 0:
        used_str = _fmt_used(used_tokens) if used_tokens > 0 else "0"
        return f"{used_str} / {_fmt_max(max_tokens)}"
    elif used_tokens > 0:
        return f"{_fmt_used(used_tokens)} tok"
    return "-"


def _extract_ctx_from_cmdline(cmdline: list[str]) -> Optional[int]:
    """Vytáhne velikost kontextu z argumentů lokálního runneru (-c, --ctx-size, --max-model-len)."""
    flags = ("-c", "--ctx-size", "--max-model-len")
    for idx, arg in enumerate(cmdline):
        for flag in flags:
            if arg == flag and idx + 1 < len(cmdline):
                try:
                    val = int(cmdline[idx + 1])
                    if val > 0:
                        return val
                except ValueError:
                    pass
            elif arg.startswith(flag + "="):
                try:
                    val = int(arg.split("=", 1)[1])
                    if val > 0:
                        return val
                except ValueError:
                    pass
    return None


def _detect_lm_studio(preferred_model: Optional[str] = None) -> Tuple[Optional[str], Optional[int], Optional[int]]:
    """
    Zjišťuje aktivně načtený model a jeho kontextové okno z LM Studio API (/api/v0/models).
    Vrací: (model_name, loaded_context_length, max_context_length).
    """
    for endpoint in ["http://127.0.0.1:1234/api/v0/models", "http://localhost:1234/api/v0/models"]:
        try:
            req = urllib.request.Request(endpoint, headers={"User-Agent": "OpenFront/1.0"})
            with _NO_PROXY_OPENER.open(req, timeout=0.35) as resp:
                data = json.loads(resp.read().decode("utf-8"))
                models = data.get("data", [])
                if not isinstance(models, list):
                    return None, None, None

                loaded = [m for m in models if isinstance(m, dict) and m.get("state") == "loaded"]
                if not loaded:
                    return None, None, None

                chosen = loaded[0]
                if preferred_model and preferred_model not in ("Hermes Agent", "-"):
                    pref_low = preferred_model.lower()
                    for m in loaded:
                        mid = str(m.get("id") or "").lower()
                        if mid == pref_low or pref_low in mid or mid in pref_low:
                            chosen = m
                            break

                model_name = chosen.get("id")
                loaded_ctx = chosen.get("loaded_context_length")
                max_ctx = chosen.get("max_context_length")
                loaded_ctx_int = int(loaded_ctx) if isinstance(loaded_ctx, (int, float)) and loaded_ctx > 0 else None
                max_ctx_int = int(max_ctx) if isinstance(max_ctx, (int, float)) and max_ctx > 0 else None
                return model_name, loaded_ctx_int, max_ctx_int
        except Exception:
            pass
    return None, None, None


def _detect_local_llm(preferred_model: Optional[str] = None) -> Tuple[int, Optional[str], Optional[int]]:
    """
    Zjišťuje využití paměti a parametry lokálního LLM (LM Studio, Ollama a procesy llama-server/ollama/vLLM).
    Vrací: (memory_mb, model_name, max_context_length).
    """
    global _discovered_llm_mem_mb, _runtime_max_context, _fallback_max_context
    ollama_mem_mb = 0
    model_name: Optional[str] = None
    runtime_ctx: Optional[int] = None
    fallback_ctx: Optional[int] = None

    # 1. Kontrola aktivních modelů v LM Studio (/api/v0/models)
    lms_name, lms_loaded_ctx, lms_max_ctx = _detect_lm_studio(preferred_model=preferred_model)
    if lms_name:
        model_name = lms_name
    if lms_loaded_ctx:
        runtime_ctx = lms_loaded_ctx
    if lms_max_ctx:
        fallback_ctx = lms_max_ctx

    # 2. Kontrola aktivních modelů v paměti Ollama (/api/ps)
    for endpoint in ["http://127.0.0.1:11434/api/ps", "http://localhost:11434/api/ps"]:
        try:
            req = urllib.request.Request(endpoint, headers={"User-Agent": "OpenFront/1.0"})
            with _NO_PROXY_OPENER.open(req, timeout=0.35) as resp:
                data = json.loads(resp.read().decode("utf-8"))
                models = data.get("models", [])
                if models:
                    m = models[0]
                    if not model_name:
                        model_name = m.get("name")
                    ol_ctx = m.get("context_length")
                    if not runtime_ctx and isinstance(ol_ctx, (int, float)) and ol_ctx > 0:
                        runtime_ctx = int(ol_ctx)
                    size_bytes = m.get("size", 0)
                    if size_bytes > 0:
                        ollama_mem_mb = int(size_bytes / (1024 * 1024))
                    break
        except Exception:
            pass

    # 3. Inspekce paměti a argumentů procesů lokálního runneru (LM Studio, llama-server, ollama, vLLM)
    proc_mem_bytes = 0
    if psutil is not None:
        try:
            keywords = ("llama-server", "ollama", "vllm", "llama.cpp", "lm-studio", "lm studio", "lmstudio")
            for p in psutil.process_iter(["name", "cmdline", "memory_info"]):
                try:
                    pname = (p.info.get("name") or "").lower()
                    cmdline = p.info.get("cmdline") or []
                    cmd = " ".join(cmdline).lower()
                    if any(k in pname or k in cmd for k in keywords):
                        if "python" in pname and "ollama" not in cmd and "vllm" not in cmd:
                            continue
                        mem_info = p.info.get("memory_info")
                        if mem_info:
                            proc_mem_bytes += mem_info.rss
                        if not runtime_ctx:
                            cmd_ctx = _extract_ctx_from_cmdline(cmdline)
                            if cmd_ctx:
                                runtime_ctx = cmd_ctx
                except (psutil.NoSuchProcess, psutil.AccessDenied):
                    pass
        except Exception:
            pass

    proc_mem_mb = int(proc_mem_bytes / (1024 * 1024))

    # 4. Zjištění velikosti a kontextu z Ollama (/api/tags a /api/show)
    model_size_mb = 0
    target_model = preferred_model or model_name
    if target_model and target_model != "Hermes Agent" and target_model != "-":
        matched_ollama_model: Optional[str] = None
        for endpoint in ["http://127.0.0.1:11434/api/tags", "http://localhost:11434/api/tags"]:
            try:
                req = urllib.request.Request(endpoint, headers={"User-Agent": "OpenFront/1.0"})
                with urllib.request.urlopen(req, timeout=0.3) as resp:
                    data = json.loads(resp.read().decode("utf-8"))
                    base_prefix = target_model.split(":")[0]
                    for m in data.get("models", []):
                        m_name = m.get("name", "")
                        if m_name == target_model or m_name.startswith(base_prefix):
                            matched_ollama_model = m_name
                            size_b = m.get("size", 0)
                            if size_b > 0:
                                model_size_mb = int(size_b / (1024 * 1024))
                            if not fallback_ctx:
                                d_ctx = m.get("details", {}).get("context_length")
                                if isinstance(d_ctx, (int, float)) and d_ctx > 0:
                                    fallback_ctx = int(d_ctx)
                            break
                if matched_ollama_model:
                    break
            except Exception:
                pass

        if matched_ollama_model and not runtime_ctx and not fallback_ctx:
            for endpoint in ["http://127.0.0.1:11434/api/show", "http://localhost:11434/api/show"]:
                try:
                    body = json.dumps({"name": matched_ollama_model}).encode("utf-8")
                    req = urllib.request.Request(
                        endpoint,
                        data=body,
                        headers={"Content-Type": "application/json", "User-Agent": "OpenFront/1.0"},
                        method="POST",
                    )
                    with _NO_PROXY_OPENER.open(req, timeout=0.35) as resp:
                        info = json.loads(resp.read().decode("utf-8"))
                        params = str(info.get("parameters") or "")
                        m_num_ctx = re.search(r"num_ctx\s+(\d+)", params)
                        if m_num_ctx:
                            val = int(m_num_ctx.group(1))
                            if val > 0:
                                runtime_ctx = val
                        if not runtime_ctx and not fallback_ctx:
                            model_info = info.get("model_info")
                            if isinstance(model_info, dict):
                                for k, v in model_info.items():
                                    if k.endswith(".context_length") and isinstance(v, (int, float)) and v > 0:
                                        fallback_ctx = int(v)
                                        break
                    break
                except Exception:
                    pass

    total_llm_mem = max(ollama_mem_mb, proc_mem_mb, model_size_mb)

    # Ukládáme nalezenou paměť do trvalé mezipaměti, aby nikdy nespadla na 0
    if total_llm_mem > 0:
        _discovered_llm_mem_mb = total_llm_mem
    elif _discovered_llm_mem_mb > 0:
        total_llm_mem = _discovered_llm_mem_mb

    with _lock:
        if runtime_ctx and runtime_ctx > 0:
            _runtime_max_context = runtime_ctx
        elif not lms_name and ollama_mem_mb == 0:
            # Žádný lokální model není aktivně načten — neuplatňuj zastaralý lokální limit
            _runtime_max_context = 0

        if fallback_ctx and fallback_ctx > 0:
            _fallback_max_context = fallback_ctx

    effective_ctx = runtime_ctx or fallback_ctx
    return total_llm_mem, model_name, effective_ctx


def _get_agent_process_memory_mb() -> int:
    """Vrací RSS paměť samotného procesu agenta v MB."""
    if psutil is not None:
        try:
            return int(psutil.Process().memory_info().rss / (1024 * 1024))
        except Exception:
            pass
    if sys.platform.startswith("linux"):
        try:
            with open("/proc/self/statm", "r") as f:
                pages = int(f.read().split()[1])
                return int((pages * os.sysconf("SC_PAGE_SIZE")) / (1024 * 1024))
        except Exception:
            pass
    return 0


def _get_field(obj: Any, *names: str) -> Any:
    """Bezpečně přečte pole ze slovníku i z objektu (např. OpenAI CompletionUsage)."""
    if obj is None:
        return None
    for name in names:
        if isinstance(obj, dict):
            val = obj.get(name)
        else:
            val = getattr(obj, name, None)
        if val is not None:
            return val
    return None


def _estimate_tokens_from_text(text: str) -> int:
    """Odhadne počet tokenů z textového fragmentu (min. 1 token pro neprázdný delta chunk)."""
    if not text:
        return 0
    length = len(text)
    if length <= 6:
        return 1
    return max(1, int(round(length / 4.0)))


def _update_turn_tok_s_locked(now: float) -> None:
    """Aktualizuje tok/s za celou dobu aktuální práce agenta (od pre_llm_call po post_llm_call)."""
    if not _turn_active or _turn_start_time <= 0.0:
        return
    total_tokens = _turn_committed_tokens + _current_iter_stream_tokens
    elapsed = now - _turn_start_time
    if elapsed > 0.1 and total_tokens > 0:
        tok_s = round(total_tokens / elapsed, 1)
        if tok_s > 0.05:
            _state["tok_s"] = tok_s


def _write_status_file_safe(sfile: str, raw_json: str) -> None:
    """Bezpečný zápis JSON souboru kompatibilní s Windows (řeší WinError 32 při souběžném čtení)."""
    parent = os.path.dirname(sfile)
    if parent:
        os.makedirs(parent, exist_ok=True)
    tmp_path = f"{sfile}.{os.getpid()}.{threading.get_ident()}.tmp"
    try:
        with open(tmp_path, "w", encoding="utf-8") as f:
            f.write(raw_json)
        for attempt in range(3):
            try:
                os.replace(tmp_path, sfile)
                return
            except PermissionError:
                if attempt < 2:
                    time.sleep(0.01)
        # Fallback pro Windows, pokud jiný proces drží soubor otevřený během os.replace
        with open(sfile, "w", encoding="utf-8") as f:
            f.write(raw_json)
    finally:
        if os.path.exists(tmp_path):
            try:
                os.remove(tmp_path)
            except OSError:
                pass


def _emit_state() -> None:
    """Odešle aktuální stav přes HTTP API i do sdílených souborů."""
    global _discovered_llm_mem_mb, _runtime_max_context, _fallback_max_context, _cached_used_tokens

    with _lock:
        current_mem = _state.get("mem_mb", 0)

    agent_mem = _get_agent_process_memory_mb()
    llm_mem = _discovered_llm_mem_mb

    with _lock:
        # Celková paměť = Python CLI agent (~270 MB) + model LLM (~7600 MB)
        total_mem = agent_mem + llm_mem
        if total_mem > 0:
            # Ochrana: nikdy nesnížíme paměť z > 1024 MB zpět na ~270 MB
            if total_mem >= current_mem or current_mem < 1024:
                _state["mem_mb"] = total_mem

        # Aktualizace zobrazení kontextového okna (využitý / maximální)
        effective_max_ctx = _runtime_max_context or _fallback_max_context
        _state["ctx"] = _format_context_window(_cached_used_tokens, effective_max_ctx)

        payload = dict(_state)

    raw_json = json.dumps(payload)

    with _emit_lock:
        # 1. HTTP POST do C# OpenFrontBase.Agent (nejnižší latence, bez systémové proxy)
        try:
            req = urllib.request.Request(
                HTTP_ENDPOINT,
                data=raw_json.encode("utf-8"),
                headers={"Content-Type": "application/json"},
                method="POST",
            )
            with _NO_PROXY_OPENER.open(req, timeout=0.25) as resp:
                pass
        except Exception:
            pass

        # 2. Zápis do sdílených souborů (fallback)
        for sfile in STATUS_FILES:
            try:
                _write_status_file_safe(sfile, raw_json)
            except Exception:
                pass


def _bg_loop() -> None:
    """Periodický daemon na pozadí zjišťující stav modelu a paměti bez blokování tokenů."""
    while True:
        try:
            with _lock:
                cname = _state.get("name")
                if _turn_active:
                    _update_turn_tok_s_locked(time.monotonic())
            _detect_local_llm(preferred_model=cname)
            _emit_state()
            time.sleep(1.5)
        except Exception:
            time.sleep(2.0)


# --- Hook callbacks pro Hermes Agent ---

def _on_session_start(*args: Any, **kwargs: Any) -> None:
    with _lock:
        model = kwargs.get("model")
        if model:
            _state["name"] = str(model).split("/")[-1].removesuffix(".gguf")
        _state["status"] = "Session started"
    _emit_state()


def _on_pre_llm_call(*args: Any, **kwargs: Any) -> None:
    global _turn_active, _turn_start_time, _turn_committed_tokens
    global _current_iter_stream_tokens, _last_stream_emit, _cached_used_tokens

    with _lock:
        _turn_active = True
        _turn_start_time = time.monotonic()
        _turn_committed_tokens = 0
        _current_iter_stream_tokens = 0
        _last_stream_emit = 0.0

        model = kwargs.get("model")
        if model:
            _state["name"] = str(model).split("/")[-1].removesuffix(".gguf")
        _state["status"] = "Thinking"

        # Přibližný výpočet vstupních tokenů před spuštěním inference
        history = kwargs.get("conversation_history")
        user_msg = kwargs.get("user_message")
        total_chars = 0
        if isinstance(history, list):
            for m in history:
                if isinstance(m, dict):
                    total_chars += len(str(m.get("content", "")))
        if user_msg:
            total_chars += len(str(user_msg))
        if total_chars > 0:
            _cached_used_tokens = int(total_chars / 3.8)

    _emit_state()


def _on_pre_api_request(*args: Any, **kwargs: Any) -> None:
    global _turn_active, _turn_start_time, _turn_committed_tokens
    global _current_iter_stream_tokens, _cached_used_tokens

    tok = kwargs.get("approx_input_tokens")
    model = kwargs.get("model")
    now = time.monotonic()

    with _lock:
        if not _turn_active:
            _turn_active = True
            _turn_start_time = now
            _turn_committed_tokens = 0
            _current_iter_stream_tokens = 0
        elif _current_iter_stream_tokens > 0:
            # Fallback pokud předchozí iterace nespustila post_api_request
            _turn_committed_tokens += _current_iter_stream_tokens
            _current_iter_stream_tokens = 0

        if tok and isinstance(tok, (int, float)) and tok > 0:
            _cached_used_tokens = int(tok)
        if model:
            _state["name"] = str(model).split("/")[-1].removesuffix(".gguf")
        _state["status"] = "Thinking"
        _update_turn_tok_s_locked(now)

    _emit_state()


def _on_post_api_request(*args: Any, **kwargs: Any) -> None:
    global _turn_active, _turn_start_time, _turn_committed_tokens, _current_iter_stream_tokens
    global _cached_used_tokens, _fallback_max_context

    usage = kwargs.get("usage")
    ctx_l = kwargs.get("context_length") or kwargs.get("max_context_length")
    assistant_chars = kwargs.get("assistant_content_chars")
    reasoning_chars = kwargs.get("reasoning_chars") or kwargs.get("assistant_reasoning_chars")
    finish_reason = str(kwargs.get("finish_reason") or "").lower()
    tool_call_count = kwargs.get("assistant_tool_call_count")
    api_duration = kwargs.get("api_duration")
    now = time.monotonic()

    with _lock:
        if not _turn_active:
            _turn_active = True
            if isinstance(api_duration, (int, float)) and api_duration > 0:
                _turn_start_time = now - float(api_duration)
            else:
                _turn_start_time = now - 0.5
            _turn_committed_tokens = 0

        iter_output_tokens = 0
        if usage is not None:
            tot = _get_field(usage, "total_tokens", "prompt_tokens", "input_tokens")
            if isinstance(tot, (int, float)) and tot > 0:
                _cached_used_tokens = int(tot)

            out = _get_field(usage, "completion_tokens", "output_tokens")
            if isinstance(out, (int, float)) and out > 0:
                iter_output_tokens = int(out)
            else:
                details = _get_field(usage, "completion_tokens_details", "output_tokens_details")
                r_tok = _get_field(details, "reasoning_tokens")
                if isinstance(r_tok, (int, float)) and r_tok > 0:
                    iter_output_tokens = int(r_tok)

        if iter_output_tokens <= 0:
            if _current_iter_stream_tokens > 0:
                iter_output_tokens = _current_iter_stream_tokens
            else:
                total_chars = 0
                if isinstance(assistant_chars, (int, float)) and assistant_chars > 0:
                    total_chars += int(assistant_chars)
                if isinstance(reasoning_chars, (int, float)) and reasoning_chars > 0:
                    total_chars += int(reasoning_chars)
                if total_chars > 0:
                    iter_output_tokens = max(1, int(total_chars / 3.8))
                elif isinstance(tool_call_count, (int, float)) and tool_call_count > 0:
                    # Lokální runner (LM Studio / Ollama) při volání nástrojů někdy nevrátí usage
                    iter_output_tokens = max(1, int(tool_call_count) * 24)

        if iter_output_tokens > 0:
            _turn_committed_tokens += iter_output_tokens
        _current_iter_stream_tokens = 0

        if ctx_l and isinstance(ctx_l, (int, float)) and ctx_l > 0:
            _fallback_max_context = int(ctx_l)

        _update_turn_tok_s_locked(now)

        # Pokud model dokončil finální odpověď bez dalšího volání nástroje, ukončíme měření tahu
        no_tools = tool_call_count == 0 or (tool_call_count is None and finish_reason in ("stop", "end_turn"))
        if no_tools and finish_reason in ("stop", "end_turn", "length"):
            _turn_active = False
            _state["status"] = "Idle"

    _emit_state()


def _on_stream_start(*args: Any, **kwargs: Any) -> None:
    global _turn_active, _turn_start_time, _turn_committed_tokens, _current_iter_stream_tokens

    with _lock:
        if not _turn_active:
            _turn_active = True
            _turn_start_time = time.monotonic()
            _turn_committed_tokens = 0
            _current_iter_stream_tokens = 0
        elif _current_iter_stream_tokens > 0:
            _turn_committed_tokens += _current_iter_stream_tokens
            _current_iter_stream_tokens = 0

        model = kwargs.get("model")
        if model:
            _state["name"] = str(model).split("/")[-1].removesuffix(".gguf")
        _state["status"] = "Generating"
    _emit_state()


def _on_stream_delta(*args: Any, **kwargs: Any) -> None:
    global _turn_active, _turn_start_time, _turn_committed_tokens
    global _current_iter_stream_tokens, _last_stream_emit

    delta = kwargs.get("delta")
    if delta is None:
        delta = kwargs.get("text") or kwargs.get("chunk") or kwargs.get("reasoning") or kwargs.get("reasoning_delta")
    kind = str(kwargs.get("kind") or "").lower()
    now = time.monotonic()
    should_emit = False

    with _lock:
        if not _turn_active:
            _turn_active = True
            _turn_start_time = now
            _turn_committed_tokens = 0
            _current_iter_stream_tokens = 0

        if isinstance(delta, str) and delta != "":
            _current_iter_stream_tokens += _estimate_tokens_from_text(delta)
        elif delta is None or kind in ("reasoning", "thinking", "tool_call", "tool"):
            _current_iter_stream_tokens += 1

        if kind in ("reasoning", "thinking"):
            _state["status"] = "Thinking"
        else:
            _state["status"] = "Generating"

        if now - _last_stream_emit >= 0.25:
            _last_stream_emit = now
            _update_turn_tok_s_locked(now)
            should_emit = True

    if should_emit:
        _emit_state()


def _on_stream_end(*args: Any, **kwargs: Any) -> None:
    now = time.monotonic()
    with _lock:
        _update_turn_tok_s_locked(now)
    _emit_state()


def _on_post_llm_call(*args: Any, **kwargs: Any) -> None:
    global _turn_active, _current_iter_stream_tokens
    now = time.monotonic()
    with _lock:
        _update_turn_tok_s_locked(now)
        _turn_active = False
        _current_iter_stream_tokens = 0
        model = kwargs.get("model")
        if model:
            _state["name"] = str(model).split("/")[-1].removesuffix(".gguf")
        _state["status"] = "Idle"
    _emit_state()


def _on_pre_tool_call(tool_name: str = "", args: Optional[dict[str, Any]] = None, **kwargs: Any) -> None:
    tname = tool_name or kwargs.get("tool_name") or ""
    now = time.monotonic()
    with _lock:
        _state["status"] = "Calling tool"
        if tname and tname != "-":
            _state["tool"] = str(tname)
        _update_turn_tok_s_locked(now)
    _emit_state()


def _on_post_tool_call(tool_name: str = "", **kwargs: Any) -> None:
    tname = tool_name or kwargs.get("tool_name") or ""
    now = time.monotonic()
    with _lock:
        _state["status"] = "Tool executed"
        if tname and tname != "-":
            _state["tool"] = str(tname)
        _update_turn_tok_s_locked(now)
    _emit_state()


def _on_interim_message(*args: Any, **kwargs: Any) -> None:
    global _turn_active, _turn_start_time, _turn_committed_tokens, _current_iter_stream_tokens
    text = kwargs.get("text") or kwargs.get("content") or ""
    now = time.monotonic()
    with _lock:
        if not _turn_active:
            _turn_active = True
            _turn_start_time = now
            _turn_committed_tokens = 0
            _current_iter_stream_tokens = 0
        if isinstance(text, str) and text and _current_iter_stream_tokens == 0:
            _turn_committed_tokens += _estimate_tokens_from_text(text)
        _update_turn_tok_s_locked(now)
    _emit_state()


def _on_session_end(*args: Any, **kwargs: Any) -> None:
    global _turn_active, _current_iter_stream_tokens
    now = time.monotonic()
    with _lock:
        _update_turn_tok_s_locked(now)
        _turn_active = False
        _current_iter_stream_tokens = 0
        _state["status"] = "Idle"
    _emit_state()


def register(ctx: Any) -> None:
    """Registrační vstupní bod pluginu volaný systémem Hermes Agent."""
    global _bg_thread_started

    ctx.register_hook("on_session_start", _on_session_start)
    ctx.register_hook("pre_llm_call", _on_pre_llm_call)
    ctx.register_hook("post_llm_call", _on_post_llm_call)
    ctx.register_hook("pre_api_request", _on_pre_api_request)
    ctx.register_hook("post_api_request", _on_post_api_request)
    ctx.register_hook("pre_tool_call", _on_pre_tool_call)
    ctx.register_hook("post_tool_call", _on_post_tool_call)
    ctx.register_hook("on_stream_start", _on_stream_start)
    ctx.register_hook("on_stream_delta", _on_stream_delta)
    ctx.register_hook("on_stream_end", _on_stream_end)
    try:
        ctx.register_hook("on_interim_message", _on_interim_message)
    except Exception:
        pass
    ctx.register_hook("on_session_end", _on_session_end)

    # Počáteční zjištění lokálního modelu a jeho paměti
    _detect_local_llm()

    if not _bg_thread_started:
        _bg_thread_started = True
        t = threading.Thread(target=_bg_loop, daemon=True, name="OpenFront-Telemetry")
        t.start()

    _emit_state()
    logger.info("OpenFrontBase Telemetry Plugin successfully registered.")
