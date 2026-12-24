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

STATUS_FILES = [
    os.path.join(tempfile.gettempdir(), "hermes_status.json"),
    os.path.expanduser("~/.hermes/status.json"),
    "/tmp/hermes_status.json"
]
HTTP_ENDPOINT = "http://127.0.0.1:28888/"

_lock = threading.Lock()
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
            with urllib.request.urlopen(req, timeout=0.3) as resp:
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
            with urllib.request.urlopen(req, timeout=0.3) as resp:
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
                    with urllib.request.urlopen(req, timeout=0.3) as resp:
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


def _emit_state() -> None:
    """Odešle aktuální stav do sdílených souborů i přes HTTP API."""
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

    # 1. Zápis do sdílených souborů
    for sfile in STATUS_FILES:
        try:
            parent = os.path.dirname(sfile)
            if parent:
                os.makedirs(parent, exist_ok=True)
            tmp_path = sfile + ".tmp"
            with open(tmp_path, "w", encoding="utf-8") as f:
                f.write(raw_json)
            os.replace(tmp_path, sfile)
        except Exception:
            pass

    # 2. HTTP POST do C# OpenFrontBase.Agent
    try:
        req = urllib.request.Request(
            HTTP_ENDPOINT,
            data=raw_json.encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST"
        )
        with urllib.request.urlopen(req, timeout=0.08) as resp:
            pass
    except Exception:
        pass


def _bg_loop() -> None:
    """Periodický daemon na pozadí zjišťující stav modelu a paměti bez blokování tokenů."""
    while True:
        try:
            with _lock:
                cname = _state.get("name")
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

    with _lock:
        if not _turn_active:
            _turn_active = True
            _turn_start_time = time.monotonic()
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

    _emit_state()


def _on_post_api_request(*args: Any, **kwargs: Any) -> None:
    global _turn_active, _turn_committed_tokens, _current_iter_stream_tokens
    global _cached_used_tokens, _fallback_max_context

    usage = kwargs.get("usage")
    ctx_l = kwargs.get("context_length") or kwargs.get("max_context_length")
    assistant_chars = kwargs.get("assistant_content_chars")
    finish_reason = str(kwargs.get("finish_reason") or "").lower()
    tool_call_count = kwargs.get("assistant_tool_call_count")
    now = time.monotonic()

    with _lock:
        iter_output_tokens = 0
        if isinstance(usage, dict):
            tot = usage.get("total_tokens") or usage.get("prompt_tokens")
            if tot and isinstance(tot, (int, float)) and tot > 0:
                _cached_used_tokens = int(tot)

            out = usage.get("completion_tokens") or usage.get("output_tokens")
            if out and isinstance(out, (int, float)) and out > 0:
                iter_output_tokens = int(out)

        if iter_output_tokens <= 0:
            if _current_iter_stream_tokens > 0:
                iter_output_tokens = _current_iter_stream_tokens
            elif isinstance(assistant_chars, (int, float)) and assistant_chars > 0:
                iter_output_tokens = max(1, int(assistant_chars / 3.8))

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
    global _current_iter_stream_tokens, _last_stream_emit

    delta = kwargs.get("delta")
    now = time.monotonic()
    should_emit = False

    with _lock:
        if delta is None or delta != "":
            _current_iter_stream_tokens += 1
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
    with _lock:
        _state["status"] = "Calling tool"
        if tname and tname != "-":
            _state["tool"] = str(tname)
    _emit_state()


def _on_post_tool_call(tool_name: str = "", **kwargs: Any) -> None:
    tname = tool_name or kwargs.get("tool_name") or ""
    with _lock:
        _state["status"] = "Tool executed"
        if tname and tname != "-":
            _state["tool"] = str(tname)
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
    ctx.register_hook("on_session_end", _on_session_end)

    # Počáteční zjištění lokálního modelu a jeho paměti
    _detect_local_llm()

    if not _bg_thread_started:
        _bg_thread_started = True
        t = threading.Thread(target=_bg_loop, daemon=True, name="OpenFront-Telemetry")
        t.start()

    _emit_state()
    logger.info("OpenFrontBase Telemetry Plugin successfully registered.")
