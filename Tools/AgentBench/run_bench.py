#!/usr/bin/env python3
"""Unified containerized Agent benchmark orchestrator for AthenaAgent.

Supports all three comparison workflows over public Harbor benchmarks (Terminal-Bench 2.0/2.1,
SWE-bench Verified, etc.) plus baseline tracking for BrowserUseBench / DesktopUseBench:
  1. Cross-agent PK (same dataset + same model): Athena vs Codex (and Claude Code / agy / etc.)
  2. Longitudinal regression / A-B ablation (before vs after, --athena-ptc, --protocol, --baseline)
  3. Multi-model / effort matrix (--models deepseek-flash,deepseek-v4-pro --effort ...)

Credentials are loaded strictly in-memory from Athena's local config.json (or env vars) and
never written to disk, command history, or reports.
"""
from __future__ import annotations

import argparse
import contextlib
import json
import os
import platform
import re
import shutil
import subprocess
import sys
import tempfile
from collections.abc import Iterator
from datetime import datetime
from pathlib import Path
from typing import Any

BENCH_DIR = Path(__file__).resolve().parent
REPO_ROOT = BENCH_DIR.parent.parent
ARTIFACTS_DIR = BENCH_DIR / ".artifacts"
BASELINES_DIR = BENCH_DIR / "baselines"
DEFAULT_JOBS_DIR = BENCH_DIR / "jobs"
DEFAULT_REPORTS_DIR = BENCH_DIR / "reports"
ATHENA_EVAL_CSPROJ = REPO_ROOT / "Tools" / "AthenaEvalCli" / "AthenaEvalCli.csproj"

sys.path.insert(0, str(BENCH_DIR))
import compare_bench  # noqa: E402


DEFAULT_CONFIG_CANDIDATES = [
    REPO_ROOT / "bin" / "Debug" / "net10.0" / "AthenaData" / "config.json",
    REPO_ROOT / "bin" / "Release" / "net10.0" / "AthenaData" / "config.json",
    Path.home() / "Library" / "Application Support" / "Athena" / "config.json",
    Path.home() / ".config" / "Athena" / "config.json",
]


def _slug(text: str) -> str:
    return re.sub(r"[^a-zA-Z0-9._-]+", "-", text).strip("-") or "run"


def _resolve_claude_settings_env() -> dict[str, str]:
    """Read host ~/.claude/settings.json env entries strictly in-memory."""
    cfg = Path.home() / ".claude" / "settings.json"
    if not cfg.is_file():
        return {}
    try:
        data = json.loads(cfg.read_text(encoding="utf-8"))
        env = data.get("env")
        if isinstance(env, dict):
            return {str(k): str(v) for k, v in env.items() if v is not None}
    except Exception:
        pass
    return {}


def _resolve_provider_credentials(
    provider_name: str,
    config_path: str | None,
    base_url_override: str | None,
    api_key_env_override: str | None,
) -> tuple[str, str, str]:
    """Return (provider_display, base_url, api_key) strictly in-memory."""
    if api_key_env_override and os.environ.get(api_key_env_override):
        key = os.environ[api_key_env_override]
        url = (base_url_override or os.environ.get("OPENAI_BASE_URL") or "https://api.deepseek.com/v1").rstrip("/")
        return provider_name, url, key

    candidates = [Path(config_path).expanduser().resolve()] if config_path else DEFAULT_CONFIG_CANDIDATES
    for cand in candidates:
        if not cand.is_file():
            continue
        data = json.loads(cand.read_text(encoding="utf-8"))
        am = data.get("aiModels") or data.get("AiModels") or {}
        providers = am.get("providers") or am.get("Providers") or []
        for p in providers:
            disp = str(p.get("displayName") or p.get("DisplayName") or "")
            pid = str(p.get("id") or p.get("Id") or "")
            if disp.lower() == provider_name.lower() or pid.lower() == provider_name.lower():
                url = (base_url_override or p.get("baseUrl") or p.get("BaseUrl") or "").rstrip("/")
                key = str(p.get("apiKey") or p.get("ApiKey") or "")
                if url and key:
                    return disp or provider_name, url, key

    env_key = os.environ.get("DEEPSEEK_API_KEY") or os.environ.get("OPENAI_API_KEY") or ""
    if env_key:
        url = (base_url_override or os.environ.get("OPENAI_BASE_URL") or "https://api.deepseek.com/v1").rstrip("/")
        return provider_name, url, env_key

    raise RuntimeError(
        f"Could not resolve provider '{provider_name}' credentials from Athena config.json or environment. "
        "Provide --config-path or set DEEPSEEK_API_KEY / --api-key-env."
    )


def _colima_available() -> bool:
    return shutil.which("colima") is not None


def _colima_running() -> bool:
    if not _colima_available():
        return False
    return subprocess.run(["colima", "status"], capture_output=True).returncode == 0


def _ensure_docker_ready() -> None:
    if subprocess.run(["docker", "info"], capture_output=True, text=True).returncode == 0:
        return
    if _colima_available():
        colima_cfg = Path.home() / ".colima" / "default" / "colima.yaml"
        if colima_cfg.is_file():
            start_cmd = ["colima", "start"]
        elif sys.platform == "darwin" and platform.machine().lower() in ("arm64", "aarch64"):
            start_cmd = [
                "colima", "start",
                "--arch", "aarch64",
                "--vm-type", "vz",
                "--vz-rosetta",
                "--cpu", "4",
                "--memory", "6",
                "--disk", "25",
                "--dns", "8.8.8.8",
                "--dns", "1.1.1.1",
            ]
        else:
            start_cmd = ["colima", "start"]
        print(f"==> Docker daemon not running; starting Colima VM ({' '.join(start_cmd)}) ...")
        subprocess.run(start_cmd, check=True)
        if subprocess.run(["docker", "info"], capture_output=True, text=True).returncode == 0:
            return
    raise RuntimeError(
        "Docker daemon is not reachable. Start Colima first:\n"
        "  colima start --arch aarch64 --vm-type vz --vz-rosetta --cpu 4 --memory 6 --disk 25 --dns 8.8.8.8 --dns 1.1.1.1"
    )


@contextlib.contextmanager
def _docker_vm_session(*, keep_vm: bool, dry_run: bool = False) -> Iterator[None]:
    """Ensure Docker/Colima is up for containerized runs, then stop Colima VM on exit unless --keep-vm."""
    if dry_run:
        yield
        return
    _ensure_docker_ready()
    try:
        yield
    finally:
        if not keep_vm and _colima_running():
            print("==> Stopping Colima VM to release memory (pass --keep-vm to keep it running) ...")
            subprocess.run(["colima", "stop"], check=False)


def _ensure_athena_tarballs() -> None:
    missing = [
        rid for rid in ("linux-arm64", "linux-x64")
        if not (ARTIFACTS_DIR / f"athena-eval-{rid}.tar.gz").is_file()
    ]
    if missing:
        raise FileNotFoundError(
            f"Missing prebuilt AthenaEvalCli artifact(s): {', '.join(missing)}. "
            "Run `python3 Tools/AgentBench/run_bench.py build-athena` first."
        )


def cmd_build_athena(args: argparse.Namespace) -> int:
    ARTIFACTS_DIR.mkdir(parents=True, exist_ok=True)
    rids = [r.strip() for r in args.rids.split(",") if r.strip()]
    published: list[tuple[str, Path]] = []
    for rid in rids:
        out_dir = ARTIFACTS_DIR / f"athena-eval-{rid}"
        tar_path = ARTIFACTS_DIR / f"athena-eval-{rid}.tar.gz"
        print(f"==> Publishing AthenaEvalCli ({rid}) ...")
        subprocess.run(
            [
                "dotnet",
                "publish",
                str(ATHENA_EVAL_CSPROJ),
                "-c",
                "Release",
                "-r",
                rid,
                "--self-contained",
                "true",
                "-p:PublishSingleFile=false",
                "-o",
                str(out_dir),
            ],
            check=True,
            cwd=str(REPO_ROOT),
        )
        print(f"==> Packaging {tar_path.name} ...")
        subprocess.run(["tar", "-czf", str(tar_path), "-C", str(out_dir), "."], check=True)
        published.append((rid, out_dir))

    if args.verify:
        with _docker_vm_session(keep_vm=args.keep_vm):
            for rid, out_dir in published:
                platform_name = "linux/arm64" if rid == "linux-arm64" else "linux/amd64"
                print(f"==> Verifying --self-check inside Docker ({platform_name}) ...")
                subprocess.run(
                    [
                        "docker",
                        "run",
                        "--rm",
                        "--platform",
                        platform_name,
                        "-v",
                        f"{out_dir}:/opt/athena:ro",
                        "-e",
                        "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1",
                        "debian:bookworm-slim",
                        "sh",
                        "-c",
                        "apt-get update -qq && apt-get install -y -qq --no-install-recommends ca-certificates libssl3 >/dev/null && /opt/athena/AthenaEvalCli --self-check",
                    ],
                    check=True,
                )
    print("AthenaEvalCli container artifacts ready in:", ARTIFACTS_DIR)
    return 0


def _build_codex_toml(model_id: str, base_url: str, env_key_name: str, wire_api: str) -> str:
    return (
        f'model = "{model_id}"\n'
        'model_provider = "custom_bench"\n\n'
        "[model_providers.custom_bench]\n"
        'name = "BenchmarkProvider"\n'
        f'base_url = "{base_url}"\n'
        f'env_key = "{env_key_name}"\n'
        f'wire_api = "{wire_api}"\n'
    )


def cmd_run(args: argparse.Namespace) -> int:
    agents = [a.strip() for a in args.agents.split(",") if a.strip()]
    models = [m.strip() for m in args.models.split(",") if m.strip()]
    if "athena" in agents:
        _ensure_athena_tarballs()

    provider_disp, base_url, api_key = _resolve_provider_credentials(
        args.provider,
        args.config_path,
        args.base_url,
        args.api_key_env,
    )

    stamp = datetime.now().strftime("%Y%m%d_%H%M%S")
    campaign_name = _slug(args.tag or f"{args.dataset}_{stamp}")
    jobs_root = Path(args.jobs_dir).expanduser().resolve() / campaign_name
    jobs_root.mkdir(parents=True, exist_ok=True)
    reports_root = Path(args.reports_dir).expanduser().resolve()
    reports_root.mkdir(parents=True, exist_ok=True)

    print("=== Athena Containerized Agent Benchmark ===")
    print(f"Dataset  : {args.dataset}")
    if args.include_task:
        print(f"Tasks    : {', '.join(args.include_task)}")
    if args.n_tasks:
        print(f"MaxTasks : {args.n_tasks}")
    print(f"Agents   : {', '.join(agents)}")
    print(f"Models   : {', '.join(models)}")
    print(f"Provider : {provider_disp} ({base_url})")
    print(f"Protocol : {args.protocol}")
    print(f"Jobs Dir : {jobs_root}")
    print()

    api_key_env = "BENCH_PROVIDER_API_KEY"
    claude_api_key_env = "CLAUDE_BENCH_API_KEY"
    claude_host_env = _resolve_claude_settings_env()
    claude_base_url = (
        args.claude_base_url
        or claude_host_env.get("ANTHROPIC_BASE_URL")
        or os.environ.get("ANTHROPIC_BASE_URL")
        or f"{base_url.removesuffix('/v1').rstrip('/')}/anthropic"
    ).rstrip("/")
    claude_api_key = (
        os.environ.get("ANTHROPIC_AUTH_TOKEN")
        or claude_host_env.get("ANTHROPIC_AUTH_TOKEN")
        or os.environ.get("ANTHROPIC_API_KEY")
        or api_key
    )
    base_env = os.environ.copy()
    base_env["PYTHONUNBUFFERED"] = "1"
    base_env[api_key_env] = api_key
    base_env[claude_api_key_env] = claude_api_key
    base_env["DEEPSEEK_API_KEY"] = api_key
    base_env["OPENAI_API_KEY"] = api_key
    base_env["OPENAI_BASE_URL"] = base_url
    base_env["ATHENA_BASE_URL"] = base_url
    base_env["ATHENA_EVAL_ARTIFACTS_DIR"] = str(ARTIFACTS_DIR)
    # Prevent host ~/.codex/auth.json from leaking into isolated Codex benchmark containers.
    base_env.pop("CODEX_AUTH_JSON_PATH", None)
    base_env.pop("CODEX_FORCE_AUTH_JSON", None)
    base_env.pop("CLAUDE_CODE_OAUTH_TOKEN", None)
    base_env.pop("CLAUDE_FORCE_OAUTH", None)
    existing_py = base_env.get("PYTHONPATH", "")
    base_env["PYTHONPATH"] = f"{BENCH_DIR}:{existing_py}" if existing_py else str(BENCH_DIR)

    harbor_api_format = (
        "openai_chat_completions"
        if args.protocol.lower() in ("chat", "chatcompletions", "openai_chat_completions")
        else "openai_responses"
    )

    completed_job_dirs: list[Path] = []

    with _docker_vm_session(keep_vm=args.keep_vm, dry_run=args.dry_run), tempfile.TemporaryDirectory(prefix="athena-bench-cfg-") as tmp_cfg_dir:
        for model_id in models:
            for agent_spec in agents:
                job_name = _slug(f"{agent_spec}__{model_id}")
                cmd: list[str] = [
                    "harbor",
                    "run",
                    "--yes",
                    "--env",
                    "docker",
                    "--jobs-dir",
                    str(jobs_root),
                    "--job-name",
                    job_name,
                    "--n-concurrent",
                    str(args.n_concurrent),
                    "--n-samples",
                    str(args.n_samples),
                    "--timeout-multiplier",
                    str(args.timeout_multiplier),
                ]

                if args.dataset_path:
                    cmd.extend(["--path", str(Path(args.dataset_path).expanduser().resolve())])
                elif agent_spec in ("claude-code", "claude"):
                    bare_model = model_id.split("/", 1)[-1]
                    claude_model_raw = args.claude_model or claude_host_env.get("ANTHROPIC_MODEL") or bare_model
                    # Prefix non-anthropic provider so Harbor routes API key into ANTHROPIC_AUTH_TOKEN (Bearer).
                    claude_harbor_model = (
                        claude_model_raw
                        if "/" in claude_model_raw
                        else f"deepseek/{claude_model_raw}"
                    )
                    cmd.extend([
                        "--agent",
                        "adapters.claude_code_offline_harbor_agent:ClaudeCodeOfflineHarborAgent",
                        "--model",
                        claude_harbor_model,
                        "--base-url",
                        claude_base_url,
                        "--api-key-name",
                        claude_api_key_env,
                        "--ak",
                        "permission_mode=bypassPermissions",
                        "--ak",
                        f"artifacts_dir={ARTIFACTS_DIR}",
                        "--ae",
                        f"ANTHROPIC_DEFAULT_SONNET_MODEL_NAME={bare_model}",
                        "--ae",
                        f"ANTHROPIC_DEFAULT_OPUS_MODEL_NAME={bare_model}",
                        "--ae",
                        f"ANTHROPIC_DEFAULT_FABLE_MODEL_NAME={bare_model}",
                        "--ae",
                        "CLAUDE_CODE_AUTO_MODE_SERVER=0",
                        "--ae",
                        "DISABLE_AUTOUPDATER=1",
                    ])
                    if args.apt_mirror:
                        cmd.extend(["--ak", f"apt_mirror={args.apt_mirror}"])
                    if args.effort:
                        cmd.extend(["--effort", args.effort.lower()])
                    for kw in args.claude_kwarg or []:
                        cmd.extend(["--ak", kw])

                else:
                    cmd.extend(["--dataset", args.dataset])

                for inc in args.include_task or []:
                    cmd.extend(["--include-task-name", inc])
                for exc in args.exclude_task or []:
                    cmd.extend(["--exclude-task-name", exc])
                if args.n_tasks is not None:
                    cmd.extend(["--n-tasks", str(args.n_tasks)])
                if args.agent_timeout_multiplier is not None:
                    cmd.extend(["--agent-timeout-multiplier", str(args.agent_timeout_multiplier)])
                if args.override_cpus is not None:
                    cmd.extend(["--override-cpus", str(args.override_cpus)])
                if args.override_memory_mb is not None:
                    cmd.extend(["--override-memory-mb", str(args.override_memory_mb)])
                if args.mounts:
                    cmd.extend(["--mounts", args.mounts])
                for ve in args.verifier_env or []:
                    cmd.extend(["--ve", ve])
                for ae in args.agent_env or []:
                    cmd.extend(["--ae", ae])

                harbor_model = model_id if "/" in model_id else f"openai/{model_id}"

                if agent_spec == "athena":
                    cmd.extend([
                        "--agent",
                        "adapters.athena_harbor_agent:AthenaHarborAgent",
                        "--model",
                        harbor_model,
                        "--base-url",
                        base_url,
                        "--api-key-name",
                        api_key_env,
                        "--api-format",
                        harbor_api_format,
                        "--ak",
                        f"protocol={'ChatCompletions' if harbor_api_format == 'openai_chat_completions' else 'Responses'}",
                        "--ak",
                        f"artifacts_dir={ARTIFACTS_DIR}",
                        "--ak",
                        f"label={job_name}",
                        "--ak",
                        f"timeout_sec={args.agent_timeout_sec}",
                    ])
                    if args.effort:
                        cmd.extend(["--ak", f"reasoning_effort={args.effort}"])
                    if args.athena_ptc is not None:
                        cmd.extend(["--ak", f"ptc={str(args.athena_ptc).lower()}"])
                    if args.athena_subagents is not None:
                        cmd.extend(["--ak", f"subagents={str(args.athena_subagents).lower()}"])
                    if args.athena_skills is not None:
                        cmd.extend(["--ak", f"skills={str(args.athena_skills).lower()}"])
                    if args.athena_max_parallel is not None:
                        cmd.extend(["--ak", f"max_parallel={args.athena_max_parallel}"])
                    if args.apt_mirror:
                        cmd.extend(["--ak", f"apt_mirror={args.apt_mirror}"])
                    for kw in args.athena_kwarg or []:
                        cmd.extend(["--ak", kw])

                elif agent_spec == "codex":
                    # Clean Codex config.toml bound to the exact same base_url and model_id.
                    bare_model = model_id.split("/", 1)[-1]
                    codex_cfg_file = Path(tmp_cfg_dir) / f"codex-{_slug(model_id)}.toml"
                    codex_cfg_file.write_text(
                        _build_codex_toml(bare_model, base_url, api_key_env, "responses"),
                        encoding="utf-8",
                    )
                    use_offline_codex = any(
                        (ARTIFACTS_DIR / f"codex-{rid}.tar.gz").is_file()
                        for rid in ("linux-x64", "linux-arm64")
                    )
                    codex_agent_ref = (
                        "adapters.codex_offline_harbor_agent:CodexOfflineHarborAgent"
                        if use_offline_codex
                        else "codex"
                    )
                    cmd.extend([
                        "--agent",
                        codex_agent_ref,
                        "--model",
                        harbor_model,
                        "--base-url",
                        base_url,
                        "--api-key-name",
                        api_key_env,
                        "--api-format",
                        "openai_responses",
                        "--ak",
                        f"config={codex_cfg_file}",
                    ])
                    if use_offline_codex:
                        cmd.extend(["--ak", f"artifacts_dir={ARTIFACTS_DIR}"])
                        if args.apt_mirror:
                            cmd.extend(["--ak", f"apt_mirror={args.apt_mirror}"])
                    if args.effort:
                        cmd.extend(["--effort", args.effort.lower()])
                    for kw in args.codex_kwarg or []:
                        cmd.extend(["--ak", kw])
                elif agent_spec in ("claude-code", "claude"):
                    bare_model = model_id.split("/", 1)[-1]
                    claude_model_raw = args.claude_model or claude_host_env.get("ANTHROPIC_MODEL") or bare_model
                    # Prefix non-anthropic provider so Harbor routes API key into ANTHROPIC_AUTH_TOKEN (Bearer).
                    claude_harbor_model = (
                        claude_model_raw
                        if "/" in claude_model_raw
                        else f"deepseek/{claude_model_raw}"
                    )
                    cmd.extend([
                        "--agent",
                        "adapters.claude_code_offline_harbor_agent:ClaudeCodeOfflineHarborAgent",
                        "--model",
                        claude_harbor_model,
                        "--base-url",
                        claude_base_url,
                        "--api-key-name",
                        claude_api_key_env,
                        "--ak",
                        "permission_mode=bypassPermissions",
                        "--ak",
                        f"artifacts_dir={ARTIFACTS_DIR}",
                        "--ae",
                        f"ANTHROPIC_DEFAULT_SONNET_MODEL_NAME={bare_model}",
                        "--ae",
                        f"ANTHROPIC_DEFAULT_OPUS_MODEL_NAME={bare_model}",
                        "--ae",
                        f"ANTHROPIC_DEFAULT_FABLE_MODEL_NAME={bare_model}",
                        "--ae",
                        "CLAUDE_CODE_AUTO_MODE_SERVER=0",
                        "--ae",
                        "DISABLE_AUTOUPDATER=1",
                    ])
                    if args.apt_mirror:
                        cmd.extend(["--ak", f"apt_mirror={args.apt_mirror}"])
                    if args.effort:
                        cmd.extend(["--effort", args.effort.lower()])
                    for kw in args.claude_kwarg or []:
                        cmd.extend(["--ak", kw])

                else:
                    # Any other Harbor built-in agent (claude-code, antigravity-cli, opencode, etc.)
                    # or custom module:Class import path.
                    cmd.extend([
                        "--agent",
                        agent_spec,
                        "--model",
                        harbor_model,
                        "--base-url",
                        base_url,
                        "--api-key-name",
                        api_key_env,
                    ])
                    if args.effort:
                        cmd.extend(["--effort", args.effort.lower()])

                if args.dry_run:
                    cmd.append("--dry-run")

                print(f"==> Running [{agent_spec}] with model [{model_id}] ...")
                proc = subprocess.run(cmd, env=base_env)
                job_dir = jobs_root / job_name
                if job_dir.is_dir():
                    completed_job_dirs.append(job_dir)
                if proc.returncode != 0:
                    print(f"[WARN] harbor exited with code {proc.returncode} for {job_name}")

    if args.dry_run or not completed_job_dirs:
        return 0

    report_md = reports_root / f"{campaign_name}.md"
    report_json = reports_root / f"{campaign_name}.json"
    cmp_args = [str(d) for d in completed_job_dirs]
    cmp_args.extend([
        "--title",
        f"Agent Benchmark Comparison — {campaign_name}",
        "--out-md",
        str(report_md),
        "--out-json",
        str(report_json),
    ])
    if args.baseline:
        cmp_args.extend(["--baseline", args.baseline])

    compare_bench.main(cmp_args)
    print()
    print(report_md.read_text(encoding="utf-8"))
    return 0


def cmd_save_baseline(args: argparse.Namespace) -> int:
    BASELINES_DIR.mkdir(parents=True, exist_ok=True)
    runs = compare_bench.load_source(args.source)
    if not runs:
        raise RuntimeError(f"No runs parsed from {args.source}")

    out_path = BASELINES_DIR / f"{_slug(args.name)}.json"
    if len(runs) == 1:
        r = runs[0]
        r.label = args.label or args.name
        payload: Any = r.to_dict()
    else:
        payload = {
            "schemaVersion": compare_bench.SCHEMA_VERSION,
            "name": args.name,
            "runs": [r.to_dict() for r in runs],
        }
    out_path.write_text(json.dumps(payload, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Baseline saved: {out_path}")
    return 0


def cmd_compare(args: argparse.Namespace) -> int:
    cmp_argv = list(args.inputs)
    if args.baseline:
        cmp_argv.extend(["--baseline", args.baseline])
    if args.title:
        cmp_argv.extend(["--title", args.title])
    if args.out_md:
        cmp_argv.extend(["--out-md", args.out_md])
    if args.out_json:
        cmp_argv.extend(["--out-json", args.out_json])
    return compare_bench.main(cmp_argv)


def _str_to_bool(v: str) -> bool:
    low = v.strip().lower()
    if low in ("1", "true", "yes", "on"):
        return True
    if low in ("0", "false", "no", "off"):
        return False
    raise argparse.ArgumentTypeError(f"Invalid boolean value: {v}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="AthenaAgent containerized benchmark runner & comparator.")
    sub = parser.add_subparsers(dest="command", required=True)

    p_build = sub.add_parser("build-athena", help="Publish Linux arm64/x64 AthenaEvalCli tarballs.")
    p_build.add_argument("--rids", default="linux-arm64,linux-x64")
    p_build.add_argument("--verify", action="store_true", help="Run Docker --self-check for each RID.")
    p_build.add_argument("--keep-vm", action="store_true", help="Keep Colima VM running after --verify instead of auto-stopping.")
    p_build.set_defaults(func=cmd_build_athena)

    p_run = sub.add_parser("run", help="Run public Harbor benchmark across agents/models and generate comparison report.")
    p_run.add_argument("--dataset", "-d", default="terminal-bench-sample@2.0")
    p_run.add_argument("--dataset-path", help="Optional local task/dataset directory instead of --dataset.")
    p_run.add_argument("--include-task", "-i", action="append", help="Include task name/glob (repeatable).")
    p_run.add_argument("--exclude-task", "-x", action="append", help="Exclude task name/glob (repeatable).")
    p_run.add_argument("--n-tasks", "-l", type=int, help="Max tasks to run.")
    p_run.add_argument("--agents", "-a", default="athena,codex", help="Comma-separated agent list (e.g. athena,codex,claude-code).")
    p_run.add_argument("--models", "-m", default="deepseek-flash", help="Comma-separated model IDs.")
    p_run.add_argument("--provider", default="Deepseek", help="Provider DisplayName/ID in Athena config.json.")
    p_run.add_argument("--config-path", help="Explicit path to Athena config.json (read-only in-memory).")
    p_run.add_argument("--base-url", help="Override OpenAI-compatible API base URL.")
    p_run.add_argument("--api-key-env", help="Override env var name containing API key.")
    p_run.add_argument("--protocol", default="Responses", help="Athena wire protocol: Responses or ChatCompletions.")
    p_run.add_argument("--effort", help="Reasoning effort (e.g. low, medium, high).")
    p_run.add_argument("--athena-ptc", type=_str_to_bool, default=None)
    p_run.add_argument("--athena-subagents", type=_str_to_bool, default=None)
    p_run.add_argument("--athena-skills", type=_str_to_bool, default=None)
    p_run.add_argument("--athena-max-parallel", type=int, default=None)
    p_run.add_argument("--athena-kwarg", action="append", help="Extra --ak key=value for Athena.")
    p_run.add_argument("--codex-kwarg", action="append", help="Extra --ak key=value for Codex.")
    p_run.add_argument("--claude-kwarg", action="append", help="Extra --ak key=value for Claude Code.")
    p_run.add_argument("--claude-base-url", help="Override Anthropic-compatible base URL for Claude Code.")
    p_run.add_argument("--claude-model", help="Override model ID passed to Claude Code (default from ~/.claude/settings.json or --models).")
    p_run.add_argument("--agent-timeout-sec", type=int, default=7200)
    p_run.add_argument("--agent-timeout-multiplier", type=float, default=None)
    p_run.add_argument("--n-concurrent", "-n", type=int, default=2)
    p_run.add_argument("--n-samples", "-k", type=int, default=1)
    p_run.add_argument("--timeout-multiplier", type=float, default=1.0)
    p_run.add_argument("--override-cpus", type=float)
    p_run.add_argument("--override-memory-mb", type=int)
    p_run.add_argument("--mounts", help="Optional Harbor --mounts JSON array for shared read/write caches.")
    p_run.add_argument("--verifier-env", "--ve", action="append", help="Extra Harbor --ve KEY=VALUE (repeatable).")
    p_run.add_argument("--agent-env", "--ae", action="append", help="Extra Harbor --ae KEY=VALUE (repeatable).")
    p_run.add_argument("--apt-mirror", help="Optional Debian/Ubuntu APT mirror base URL applied symmetrically to both agents.")
    p_run.add_argument("--tag", help="Campaign tag / report file stem.")
    p_run.add_argument("--baseline", help="Optional baseline JSON or Harbor job dir for longitudinal diff.")
    p_run.add_argument("--jobs-dir", default=str(DEFAULT_JOBS_DIR))
    p_run.add_argument("--reports-dir", default=str(DEFAULT_REPORTS_DIR))
    p_run.add_argument("--dry-run", action="store_true")
    p_run.add_argument("--keep-vm", action="store_true", help="Keep Colima VM running after benchmark finishes (default: auto-stop to free RAM).")
    p_run.set_defaults(func=cmd_run)

    p_base = sub.add_parser("save-baseline", help="Save a normalized secret-free baseline scorecard.")
    p_base.add_argument("source", help="Harbor job dir, normalized JSON, or Browser/DesktopUseBench scorecard JSON.")
    p_base.add_argument("--name", required=True, help="Baseline filename stem under Tools/AgentBench/baselines/.")
    p_base.add_argument("--label", help="Display label inside the saved baseline.")
    p_base.set_defaults(func=cmd_save_baseline)

    p_cmp = sub.add_parser("compare", help="Compare multiple Harbor runs / baselines / Browser & Desktop scorecards.")
    p_cmp.add_argument("inputs", nargs="+")
    p_cmp.add_argument("--baseline")
    p_cmp.add_argument("--title", default="Athena Agent Benchmark Comparison Report")
    p_cmp.add_argument("--out-md")
    p_cmp.add_argument("--out-json")
    p_cmp.set_defaults(func=cmd_compare)

    parsed = parser.parse_args(argv)
    return parsed.func(parsed)


if __name__ == "__main__":
    raise SystemExit(main())
