#!/usr/bin/env python3
"""Unified benchmark normalizer and 3-way comparator for AthenaAgent.

Supports four input sources:
  1. Harbor job directory (cross-agent PK: Athena vs Codex vs Claude Code vs agy, etc.)
  2. Normalized scorecard JSON (`schemaVersion == "athena-agent-bench/v1"`)
  3. BrowserUseBench scorecard JSON (`Tools/BrowserUseBench`)
  4. DesktopUseBench scorecard JSON (`Tools/DesktopUseBench`)

Produces Markdown + JSON comparison reports covering:
  - Cross-agent / cross-variant / cross-model summary matrix
  - Task-by-task win/loss matrix + gap highlights
  - Longitudinal diff against a saved `--baseline` (Fixed / Regressed / Deltas)
"""
from __future__ import annotations

import argparse
import json
import math
import statistics
import sys
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any


SCHEMA_VERSION = "athena-agent-bench/v1"


@dataclass
class TaskTrialRecord:
    task_id: str
    passed: bool
    score: float
    status: str  # PASS | FAIL | ERROR | TIMEOUT
    elapsed_ms: float | None = None
    agent_elapsed_ms: float | None = None
    input_tokens: int | None = None
    cache_tokens: int | None = None
    output_tokens: int | None = None
    turns: int | None = None
    tool_calls: int | None = None
    tool_failures: int | None = None
    note: str = ""


@dataclass
class NormalizedRun:
    schemaVersion: str = SCHEMA_VERSION
    label: str = ""
    sourceType: str = ""  # harbor | browser-use | desktop-use | normalized
    sourcePath: str = ""
    suite: str = ""
    agent: str = ""
    model: str = ""
    variant: str = ""
    generatedAtUtc: str = field(
        default_factory=lambda: datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    )
    trials: list[TaskTrialRecord] = field(default_factory=list)

    @property
    def total(self) -> int:
        return len(self.trials)

    @property
    def passed(self) -> int:
        return sum(1 for t in self.trials if t.passed)

    @property
    def errors(self) -> int:
        return sum(1 for t in self.trials if t.status in ("ERROR", "TIMEOUT"))

    @property
    def pass_rate(self) -> float:
        return (100.0 * self.passed / self.total) if self.total else 0.0

    @property
    def avg_score(self) -> float:
        return statistics.mean(t.score for t in self.trials) if self.trials else 0.0

    def avg_field(self, attr: str) -> float | None:
        vals = [getattr(t, attr) for t in self.trials if getattr(t, attr) is not None]
        return statistics.mean(vals) if vals else None

    def sum_field(self, attr: str) -> int | None:
        vals = [getattr(t, attr) for t in self.trials if getattr(t, attr) is not None]
        return int(sum(vals)) if vals else None

    def cache_hit_rate(self) -> float | None:
        total_in = self.sum_field("input_tokens")
        total_cache = self.sum_field("cache_tokens")
        if total_in and total_in > 0 and total_cache is not None:
            return 100.0 * total_cache / total_in
        return None

    def to_dict(self) -> dict[str, Any]:
        return {
            "schemaVersion": self.schemaVersion,
            "label": self.label,
            "sourceType": self.sourceType,
            "sourcePath": self.sourcePath,
            "suite": self.suite,
            "agent": self.agent,
            "model": self.model,
            "variant": self.variant,
            "generatedAtUtc": self.generatedAtUtc,
            "summary": {
                "passed": self.passed,
                "total": self.total,
                "errors": self.errors,
                "passRatePct": round(self.pass_rate, 2),
                "avgScore": round(self.avg_score, 2),
                "avgElapsedMs": _round_opt(self.avg_field("elapsed_ms"), 1),
                "avgAgentElapsedMs": _round_opt(self.avg_field("agent_elapsed_ms"), 1),
                "avgInputTokens": _round_opt(self.avg_field("input_tokens"), 1),
                "avgCacheTokens": _round_opt(self.avg_field("cache_tokens"), 1),
                "avgOutputTokens": _round_opt(self.avg_field("output_tokens"), 1),
                "cacheHitRatePct": _round_opt(self.cache_hit_rate(), 2),
                "avgTurns": _round_opt(self.avg_field("turns"), 2),
                "avgToolCalls": _round_opt(self.avg_field("tool_calls"), 2),
            },
            "trials": [asdict(t) for t in self.trials],
        }


def _round_opt(val: float | None, digits: int = 1) -> float | None:
    if val is None or math.isnan(val):
        return None
    return round(val, digits)


def _parse_iso_duration_ms(timing: dict[str, Any] | None) -> float | None:
    if not isinstance(timing, dict):
        return None
    s = timing.get("started_at")
    e = timing.get("finished_at")
    if not s or not e:
        return None
    try:
        dt_s = datetime.fromisoformat(str(s).replace("Z", "+00:00"))
        dt_e = datetime.fromisoformat(str(e).replace("Z", "+00:00"))
        return max(0.0, (dt_e - dt_s).total_seconds() * 1000.0)
    except Exception:
        return None


def _extract_atif_counts(trial_dir: Path) -> tuple[int | None, int | None, int | None]:
    traj_path = trial_dir / "agent" / "trajectory.json"
    if not traj_path.is_file():
        return None, None, None
    try:
        traj = json.loads(traj_path.read_text(encoding="utf-8"))
        steps = traj.get("steps") or []
        turns = 0
        tool_calls = 0
        tool_failures = 0
        for step in steps:
            if step.get("source") == "agent":
                turns += 1
                tcs = step.get("tool_calls") or []
                tool_calls += len(tcs)
                obs = step.get("observation") or {}
                for res in obs.get("results") or []:
                    rex = res.get("extra") or {}
                    meta = rex.get("tool_result_metadata") or {}
                    if rex.get("tool_result_is_error") is True or meta.get("is_error") is True:
                        tool_failures += 1
        return (turns if turns > 0 else None), tool_calls, tool_failures
    except Exception:
        return None, None, None


def _extract_reward_score(verifier_result: dict[str, Any] | None) -> tuple[bool, float, str]:
    if not isinstance(verifier_result, dict):
        return False, 0.0, "no verifier result"
    rewards = verifier_result.get("rewards")
    if isinstance(rewards, dict) and rewards:
        if "reward" in rewards and isinstance(rewards["reward"], (int, float)):
            r = float(rewards["reward"])
            score = r * 100.0 if 0.0 <= r <= 1.0 else r
            return r >= 1.0 - 1e-9, score, f"reward={r:g}"
        numeric = [float(v) for v in rewards.values() if isinstance(v, (int, float))]
        if numeric:
            avg = statistics.mean(numeric)
            score = avg * 100.0 if 0.0 <= avg <= 1.0 else avg
            return all(v >= 1.0 - 1e-9 for v in numeric), score, ", ".join(
                f"{k}={v}" for k, v in rewards.items()
            )
    return False, 0.0, "empty rewards"


def load_harbor_job(job_dir: Path, label_override: str | None = None) -> NormalizedRun:
    job_result_path = job_dir / "result.json"
    job_config_path = job_dir / "config.json"

    suite = ""
    agent_name = ""
    model_name = ""
    variant_parts: list[str] = []

    if job_config_path.is_file():
        try:
            jcfg = json.loads(job_config_path.read_text(encoding="utf-8"))
            datasets = jcfg.get("datasets") or []
            if datasets and isinstance(datasets[0], dict):
                ds = datasets[0]
                ds_name = ds.get("name") or ds.get("path") or ""
                ds_ver = ds.get("version") or ""
                suite = f"{ds_name}@{ds_ver}" if ds_ver and not ds_ver.startswith("sha256:") else ds_name
            agents = jcfg.get("agents") or []
            if agents and isinstance(agents[0], dict):
                a0 = agents[0]
                agent_name = a0.get("name") or a0.get("import_path") or ""
                model_name = a0.get("model_name") or ""
                kwargs = a0.get("kwargs") or {}
                for k in ("protocol", "reasoning_effort", "ptc", "subagents", "max_parallel"):
                    if k in kwargs and kwargs[k] is not None:
                        variant_parts.append(f"{k}={kwargs[k]}")
        except Exception:
            pass

    trial_dirs = sorted(
        p for p in job_dir.iterdir()
        if p.is_dir() and (p / "result.json").is_file()
    )

    trials: list[TaskTrialRecord] = []
    for tdir in trial_dirs:
        try:
            tr = json.loads((tdir / "result.json").read_text(encoding="utf-8"))
        except Exception:
            continue

        task_id = tr.get("task_name") or tdir.name
        ai = tr.get("agent_info") or {}
        if not agent_name and ai.get("name"):
            agent_name = ai["name"]
        if not model_name and isinstance(ai.get("model_info"), dict):
            mi = ai["model_info"]
            model_name = mi.get("name") or ""
            if mi.get("provider") and model_name and "/" not in model_name:
                model_name = f"{mi['provider']}/{model_name}"

        exc = tr.get("exception_info")
        vr = tr.get("verifier_result")
        ar = tr.get("agent_result") or {}
        meta = (ar.get("metadata") or {}) if isinstance(ar, dict) else {}
        athena_meta = meta.get("athena") if isinstance(meta, dict) else None

        # Also inspect athena-trace.json directly if present
        trace_file = tdir / "agent" / "athena-trace.json"
        trace_data: dict[str, Any] = {}
        if trace_file.is_file():
            try:
                trace_data = json.loads(trace_file.read_text(encoding="utf-8"))
            except Exception:
                pass

        passed, score, reward_note = _extract_reward_score(vr)
        status = "PASS" if passed else "FAIL"
        note = reward_note

        if isinstance(exc, dict) and exc:
            exc_type = str(exc.get("exception_type") or "Error")
            exc_msg = str(exc.get("exception_message") or "").splitlines()[0][:120]
            if not passed:
                status = "TIMEOUT" if "Timeout" in exc_type else "ERROR"
            note = f"{exc_type}: {exc_msg}" if exc_msg else exc_type

        elapsed_ms = _parse_iso_duration_ms(
            {"started_at": tr.get("started_at"), "finished_at": tr.get("finished_at")}
        )
        agent_ms = _parse_iso_duration_ms(tr.get("agent_execution"))

        in_tok = ar.get("n_input_tokens") if isinstance(ar, dict) else None
        cache_tok = ar.get("n_cache_tokens") if isinstance(ar, dict) else None
        out_tok = ar.get("n_output_tokens") if isinstance(ar, dict) else None

        turns: int | None = None
        tool_calls: int | None = None
        tool_failures: int | None = None

        if isinstance(athena_meta, dict) and athena_meta:
            if agent_ms is None and isinstance(athena_meta.get("wallMs"), (int, float)):
                agent_ms = float(athena_meta["wallMs"])
            turns = athena_meta.get("modelRounds")
            tool_calls = athena_meta.get("toolCallsTotal")
            tool_failures = athena_meta.get("toolCallsFailed")
            if not variant_parts and athena_meta.get("protocol"):
                variant_parts.append(f"protocol={athena_meta['protocol']}")
        elif trace_data:
            if in_tok is None:
                in_tok = trace_data.get("inputTokens")
            if cache_tok is None:
                cache_tok = trace_data.get("cachedInputTokens")
            if out_tok is None:
                out_tok = trace_data.get("outputTokens")
            if agent_ms is None and isinstance(trace_data.get("wallMs"), (int, float)):
                agent_ms = float(trace_data["wallMs"])
            turns = trace_data.get("modelRounds")
            tool_calls = trace_data.get("toolCallsTotal")
            tool_failures = trace_data.get("toolCallsFailed")
        else:
            turns, tool_calls, tool_failures = _extract_atif_counts(tdir)

        trials.append(
            TaskTrialRecord(
                task_id=task_id,
                passed=passed,
                score=round(score, 2),
                status=status,
                elapsed_ms=_round_opt(elapsed_ms, 1),
                agent_elapsed_ms=_round_opt(agent_ms, 1),
                input_tokens=in_tok if isinstance(in_tok, int) else None,
                cache_tokens=cache_tok if isinstance(cache_tok, int) else None,
                output_tokens=out_tok if isinstance(out_tok, int) else None,
                turns=turns if isinstance(turns, int) else None,
                tool_calls=tool_calls if isinstance(tool_calls, int) else None,
                tool_failures=tool_failures if isinstance(tool_failures, int) else None,
                note=note,
            )
        )

    short_agent = agent_name.split(":")[-1] if ":" in agent_name else agent_name
    if short_agent == "AthenaHarborAgent":
        short_agent = "athena"
    elif short_agent == "ClaudeCodeOfflineHarborAgent":
        short_agent = "claude-code"
    elif short_agent == "CodexOfflineHarborAgent":
        short_agent = "codex"
    variant = ",".join(variant_parts)
    default_label = f"{short_agent or job_dir.name} ({model_name})" if model_name else (short_agent or job_dir.name)
    if variant:
        default_label = f"{default_label} [{variant}]"

    return NormalizedRun(
        label=label_override or default_label,
        sourceType="harbor",
        sourcePath=str(job_dir),
        suite=suite or "harbor",
        agent=short_agent or "unknown",
        model=model_name or "unknown",
        variant=variant,
        trials=trials,
    )


def load_computer_use_scorecard(json_path: Path, label_override: str | None = None) -> list[NormalizedRun]:
    """Load BrowserUseBench or DesktopUseBench scorecard JSON (splits per model)."""
    raw = json.loads(json_path.read_text(encoding="utf-8"))
    if not isinstance(raw, list):
        raise ValueError(f"Expected list in computer-use scorecard: {json_path}")

    is_desktop = "desktop" in json_path.name.lower() or any(
        isinstance(r, dict) and str(r.get("Scenario", "")).startswith("D") for r in raw
    )
    suite = "desktop-use-bench" if is_desktop else "browser-use-bench"

    grouped: dict[tuple[str, str, str], list[dict[str, Any]]] = {}
    for row in raw:
        if not isinstance(row, dict):
            continue
        prov = str(row.get("Provider") or "unknown")
        model = str(row.get("Model") or "unknown")
        wire = str(row.get("ResolvedWireMode") or row.get("Protocol") or "")
        grouped.setdefault((prov, model, wire), []).append(row)

    runs: list[NormalizedRun] = []
    for (prov, model, wire), rows in grouped.items():
        trials: list[TaskTrialRecord] = []
        for r in rows:
            passed = bool(r.get("Passed"))
            score = float(r.get("Score") or (100.0 if passed else 0.0))
            scen = str(r.get("Scenario") or "unknown")
            rnd = r.get("Round")
            task_id = f"{scen}#R{rnd}" if isinstance(rnd, int) and rnd > 1 else scen
            trials.append(
                TaskTrialRecord(
                    task_id=task_id,
                    passed=passed,
                    score=round(score, 2),
                    status="PASS" if passed else "FAIL",
                    elapsed_ms=float(r["ElapsedMs"]) if r.get("ElapsedMs") is not None else None,
                    agent_elapsed_ms=float(r["ElapsedMs"]) if r.get("ElapsedMs") is not None else None,
                    turns=int(r["Turns"]) if r.get("Turns") is not None else None,
                    note=str(r.get("Note") or "")[:140],
                )
            )
        lbl = label_override or f"athena/{suite} ({prov}:{model})"
        if len(grouped) > 1 and label_override:
            lbl = f"{label_override} [{model}]"
        runs.append(
            NormalizedRun(
                label=lbl,
                sourceType="desktop-use" if is_desktop else "browser-use",
                sourcePath=str(json_path),
                suite=suite,
                agent="athena",
                model=model,
                variant=wire,
                trials=trials,
            )
        )
    return runs


def load_normalized_json(json_path: Path, label_override: str | None = None) -> list[NormalizedRun]:
    data = json.loads(json_path.read_text(encoding="utf-8"))
    if isinstance(data, dict) and data.get("schemaVersion") == SCHEMA_VERSION:
        if "runs" in data and isinstance(data["runs"], list):
            items = data["runs"]
        else:
            items = [data]
        runs: list[NormalizedRun] = []
        for item in items:
            trials = [TaskTrialRecord(**t) for t in item.get("trials", [])]
            runs.append(
                NormalizedRun(
                    schemaVersion=SCHEMA_VERSION,
                    label=label_override or item.get("label") or json_path.stem,
                    sourceType=item.get("sourceType") or "normalized",
                    sourcePath=str(json_path),
                    suite=item.get("suite") or "",
                    agent=item.get("agent") or "unknown",
                    model=item.get("model") or "unknown",
                    variant=item.get("variant") or "",
                    generatedAtUtc=item.get("generatedAtUtc") or "",
                    trials=trials,
                )
            )
        return runs
    if isinstance(data, list):
        return load_computer_use_scorecard(json_path, label_override)
    raise ValueError(f"Unsupported JSON scorecard format: {json_path}")


def load_source(spec: str) -> list[NormalizedRun]:
    """Load `path` or `label=path` into one or more NormalizedRun objects."""
    label_override: str | None = None
    path_str = spec
    if "=" in spec and not Path(spec).exists():
        maybe_label, maybe_path = spec.split("=", 1)
        if maybe_label and Path(maybe_path).expanduser().exists():
            label_override = maybe_label.strip()
            path_str = maybe_path.strip()

    path = Path(path_str).expanduser().resolve()
    if not path.exists():
        raise FileNotFoundError(f"Benchmark input not found: {path}")

    if path.is_dir():
        # Either a single Harbor job dir or a parent dir containing multiple Harbor job dirs
        if (path / "config.json").is_file() or any(
            (c / "result.json").is_file() for c in path.iterdir() if c.is_dir()
        ):
            # Distinguish job dir vs batch dir of job dirs
            direct_trials = [
                c for c in path.iterdir()
                if c.is_dir() and (c / "result.json").is_file() and (c / "verifier").exists()
            ]
            if (path / "config.json").is_file() or direct_trials:
                return [load_harbor_job(path, label_override)]
        sub_jobs = sorted(
            c for c in path.iterdir()
            if c.is_dir() and ((c / "config.json").is_file() or (c / "result.json").is_file())
        )
        if sub_jobs:
            out: list[NormalizedRun] = []
            for sj in sub_jobs:
                out.append(load_harbor_job(sj, None))
            return out
        return [load_harbor_job(path, label_override)]

    return load_normalized_json(path, label_override)


def _fmt_ms(val: float | None) -> str:
    if val is None:
        return "—"
    return f"{val / 1000.0:.1f}s" if val >= 1000.0 else f"{val:.0f}ms"


def _fmt_int(val: float | int | None) -> str:
    if val is None:
        return "—"
    return f"{int(round(val)):,}"


def _fmt_pct(val: float | None) -> str:
    if val is None:
        return "—"
    return f"{val:.1f}%"


def _fmt_delta(curr: float | None, base: float | None, suffix: str = "", invert_good: bool = False) -> str:
    if curr is None or base is None:
        return "—"
    diff = curr - base
    if abs(diff) < 1e-6:
        return f"0{suffix}"
    sign = "+" if diff > 0 else ""
    return f"{sign}{diff:.1f}{suffix}"


def render_comparison_markdown(
    runs: list[NormalizedRun],
    baseline: NormalizedRun | None = None,
    title: str = "Athena Agent Benchmark Comparison Report",
) -> str:
    lines: list[str] = []
    now_local = datetime.now().astimezone().strftime("%Y-%m-%d %H:%M:%S %z")
    suites = sorted({r.suite for r in runs if r.suite})

    lines.append(f"# {title}")
    lines.append("")
    lines.append(f"- **Generated**: {now_local}")
    if suites:
        lines.append(f"- **Benchmark Suite(s)**: {', '.join(f'`{s}`' for s in suites)}")
    if baseline:
        lines.append(f"- **Baseline**: `{baseline.label}` ({baseline.passed}/{baseline.total}, {baseline.pass_rate:.1f}%)")
    lines.append("")

    # 1. Overall Summary Matrix (Cross-Agent & Cross-Model)
    lines.append("## 1. Summary Comparison (Cross-Agent / Cross-Model)")
    lines.append("")
    lines.append(
        "| Label | Agent | Model | Pass | Pass Rate | Avg Score | Avg Agent Time | Avg In / Cache / Out Tok | Cache Hit | Avg Turns / Tools | Errors |"
    )
    lines.append("| --- | --- | --- | :---: | :---: | :---: | :---: | :---: | :---: | :---: | :---: |")

    for r in runs:
        avg_in = _fmt_int(r.avg_field("input_tokens"))
        avg_ca = _fmt_int(r.avg_field("cache_tokens"))
        avg_out = _fmt_int(r.avg_field("output_tokens"))
        tok_col = f"{avg_in} / {avg_ca} / {avg_out}" if avg_in != "—" else "—"
        turns = r.avg_field("turns")
        tools = r.avg_field("tool_calls")
        tt_col = (
            f"{turns:.1f} / {tools:.1f}"
            if turns is not None and tools is not None
            else (f"{turns:.1f} / —" if turns is not None else (f"— / {tools:.1f}" if tools is not None else "—"))
        )
        lines.append(
            f"| {r.label} | `{r.agent}` | `{r.model}` | {r.passed}/{r.total} | "
            f"**{r.pass_rate:.1f}%** | {r.avg_score:.1f} | {_fmt_ms(r.avg_field('agent_elapsed_ms') or r.avg_field('elapsed_ms'))} | "
            f"{tok_col} | {_fmt_pct(r.cache_hit_rate())} | {tt_col} | {r.errors} |"
        )
    lines.append("")

    # 2. Longitudinal Diff vs Baseline
    if baseline is not None:
        lines.append("## 2. Longitudinal Diff vs Baseline")
        lines.append("")
        lines.append(
            "| Run | Δ Pass Rate | Δ Avg Score | Δ Avg Time | Δ Avg Input Tok | Fixed (Newly Passed) | Regressed (Newly Failed) |"
        )
        lines.append("| --- | :---: | :---: | :---: | :---: | --- | --- |")
        base_map = {t.task_id: t for t in baseline.trials}
        for r in runs:
            curr_map = {t.task_id: t for t in r.trials}
            shared = sorted(set(base_map) & set(curr_map))
            fixed = [tid for tid in shared if not base_map[tid].passed and curr_map[tid].passed]
            regressed = [tid for tid in shared if base_map[tid].passed and not curr_map[tid].passed]
            dt_curr = r.avg_field("agent_elapsed_ms") or r.avg_field("elapsed_ms")
            dt_base = baseline.avg_field("agent_elapsed_ms") or baseline.avg_field("elapsed_ms")
            dt_str = (
                _fmt_delta(dt_curr / 1000.0, dt_base / 1000.0, "s")
                if dt_curr is not None and dt_base is not None
                else "—"
            )
            tok_curr = r.avg_field("input_tokens")
            tok_base = baseline.avg_field("input_tokens")
            if tok_curr is not None and tok_base is not None:
                tdiff = int(round(tok_curr - tok_base))
                tok_str = f"{tdiff:+,}" if tdiff != 0 else "0"
            else:
                tok_str = "—"
            lines.append(
                f"| {r.label} | {_fmt_delta(r.pass_rate, baseline.pass_rate, '%')} | "
                f"{_fmt_delta(r.avg_score, baseline.avg_score)} | {dt_str} | {tok_str} | "
                f"{', '.join(f'`{x}`' for x in fixed) or '—'} | "
                f"{', '.join(f'`{x}`' for x in regressed) or '—'} |"
            )
        lines.append("")

    # 3. Task-by-Task Win/Loss Matrix
    all_tasks = sorted({t.task_id for r in runs for t in r.trials})
    if all_tasks:
        lines.append("## 3. Task-by-Task Comparison Matrix")
        lines.append("")
        header = "| Task | " + " | ".join(r.label for r in runs) + " |"
        sep = "| --- | " + " | ".join(":---:" for _ in runs) + " |"
        lines.append(header)
        lines.append(sep)
        run_maps = [{t.task_id: t for t in r.trials} for r in runs]
        for tid in all_tasks:
            cells: list[str] = []
            for rm in run_maps:
                t = rm.get(tid)
                if t is None:
                    cells.append("—")
                else:
                    icon = "PASS" if t.passed else t.status
                    dur = _fmt_ms(t.agent_elapsed_ms or t.elapsed_ms)
                    cells.append(f"**{icon}** ({t.score:.0f}, {dur})")
            lines.append(f"| `{tid}` | " + " | ".join(cells) + " |")
        lines.append("")

        # 4. Pairwise Gap Analysis when >= 2 runs share tasks
        if len(runs) >= 2:
            lines.append("## 4. Pairwise Gap Highlights")
            lines.append("")
            ref = next((r for r in runs if r.agent == "athena"), runs[0])
            ref_map = {t.task_id: t for t in ref.trials}
            found_gap = False
            for other in runs:
                if other is ref:
                    continue
                other_map = {t.task_id: t for t in other.trials}
                shared = sorted(set(ref_map) & set(other_map))
                if not shared:
                    continue
                only_other = [tid for tid in shared if other_map[tid].passed and not ref_map[tid].passed]
                only_ref = [tid for tid in shared if ref_map[tid].passed and not other_map[tid].passed]
                both_pass = [tid for tid in shared if ref_map[tid].passed and other_map[tid].passed]
                both_fail = [tid for tid in shared if not ref_map[tid].passed and not other_map[tid].passed]
                found_gap = True
                lines.append(f"### `{ref.label}` vs `{other.label}` ({len(shared)} shared tasks)")
                lines.append(f"- **Both PASS ({len(both_pass)})**: {', '.join(f'`{x}`' for x in both_pass) or '—'}")
                lines.append(f"- **Only `{ref.label}` PASS ({len(only_ref)})**: {', '.join(f'`{x}`' for x in only_ref) or '—'}")
                lines.append(f"- **Only `{other.label}` PASS ({len(only_other)})**: {', '.join(f'`{x}`' for x in only_other) or '—'}")
                lines.append(f"- **Both FAIL ({len(both_fail)})**: {', '.join(f'`{x}`' for x in both_fail) or '—'}")
                lines.append("")
            if not found_gap:
                lines.append("_No overlapping tasks across runs._")
                lines.append("")

    return "\n".join(lines).rstrip() + "\n"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Compare benchmark runs across agents, versions, and models.")
    parser.add_argument(
        "inputs",
        nargs="+",
        help="Harbor job dirs, normalized JSONs, or BrowserUseBench/DesktopUseBench scorecard JSONs (optional label=path).",
    )
    parser.add_argument(
        "--baseline",
        help="Optional baseline scorecard JSON or Harbor job dir for longitudinal diff.",
    )
    parser.add_argument("--title", default="Athena Agent Benchmark Comparison Report")
    parser.add_argument("--out-md", help="Write Markdown comparison report to this path.")
    parser.add_argument("--out-json", help="Write normalized combined JSON to this path.")
    args = parser.parse_args(argv)

    runs: list[NormalizedRun] = []
    for spec in args.inputs:
        runs.extend(load_source(spec))

    baseline_run: NormalizedRun | None = None
    if args.baseline:
        base_runs = load_source(args.baseline)
        if base_runs:
            baseline_run = base_runs[0]

    md = render_comparison_markdown(runs, baseline=baseline_run, title=args.title)
    if args.out_md:
        out_md = Path(args.out_md).expanduser().resolve()
        out_md.parent.mkdir(parents=True, exist_ok=True)
        out_md.write_text(md, encoding="utf-8")
        print(f"Markdown report written: {out_md}")
    else:
        print(md)

    if args.out_json:
        out_json = Path(args.out_json).expanduser().resolve()
        out_json.parent.mkdir(parents=True, exist_ok=True)
        payload = {
            "schemaVersion": SCHEMA_VERSION,
            "generatedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "baseline": baseline_run.to_dict() if baseline_run else None,
            "runs": [r.to_dict() for r in runs],
        }
        out_json.write_text(json.dumps(payload, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"Normalized JSON written: {out_json}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
