from __future__ import annotations

import json
import os
import re
import shlex
import uuid
from pathlib import Path
from typing import Any, override

from pydantic import Field

from harbor.agents.agent_auth_resolution import (
    ModelConnectionSpec,
    ProviderAccess,
    require_api_key_for_default_endpoint,
)
from harbor.agents.capabilities import AgentCapabilities
from harbor.agents.installed.base import BaseInstalledAgent, with_prompt_template
from harbor.agents.options import InstalledAgentOptions
from harbor.environments.base import BaseEnvironment
from harbor.models.agent.context import AgentContext
from harbor.models.model_api_format import ModelApiFormat

from adapters._apt_mirror import build_apt_mirror_shell_command, resolve_apt_mirror


_ANSI_RE = re.compile(r"\x1b\[[0-9;?]*[a-zA-Z]")


def _strip_ansi(text: str) -> str:
    return _ANSI_RE.sub("", text)


DEFAULT_ARTIFACTS_DIR = Path(__file__).resolve().parent.parent / ".artifacts"


class AthenaOptions(InstalledAgentOptions):
    protocol: str | None = Field(
        default=None,
        description="Athena OpenAI wire protocol override: Responses or ChatCompletions.",
    )
    reasoning_effort: str | None = Field(
        default=None,
        description="Athena main-effort: Auto, Minimal, Low, Medium, High, XHigh.",
    )
    ptc: bool | None = Field(
        default=None,
        description="Enable programmatic tool calling (PTC) for ablation runs.",
    )
    subagents: bool | None = Field(
        default=None,
        description="Enable Athena sub-agents (default true).",
    )
    skills: bool | None = Field(
        default=None,
        description="Enable Athena built-in skills (default true).",
    )
    max_parallel: int | None = Field(
        default=None,
        description="Max parallel tool calls (default 4).",
    )
    office_mode: str | None = Field(
        default=None,
        description="Office tools mode: Auto, On, Off.",
    )
    approval_mode: str = Field(
        default="Off",
        description="Approval mode inside disposable container (default Off).",
    )
    timeout_sec: int = Field(
        default=7200,
        description="Per-task AthenaEvalCli internal timeout cap in seconds (default 7200 so Harbor governs equal timeouts across agents).",
    )
    artifacts_dir: str | None = Field(
        default=None,
        description="Directory containing athena-eval-linux-{arm64,x64}.tar.gz.",
    )
    apt_mirror: str | None = Field(
        default=None,
        description="Optional Debian/Ubuntu APT mirror base URL (e.g. http://mirrors.tuna.tsinghua.edu.cn).",
    )
    label: str = Field(
        default="athena-harbor",
        description="Trace label recorded inside athena-trace.json.",
    )


class AthenaHarborAgent(BaseInstalledAgent):
    """Harbor adapter that installs and runs AthenaEvalCli inside task containers.

    Uploads the pre-published self-contained Linux tarball matching the container's
    CPU architecture (`aarch64` -> `linux-arm64`, `x86_64` -> `linux-x64`), runs
    AthenaEvalCli with `--sandbox-unrestricted-fs true` inside the disposable
    benchmark container, and maps `athena-trace.json` back into Harbor's
    `AgentContext` for apples-to-apples comparison against Codex / Claude Code.
    """

    capabilities = AgentCapabilities(
        base_url=True,
        reasoning_effort=True,
    )

    MODEL_CONNECTION = ModelConnectionSpec(
        default_provider="openai",
        agent_provider_access=ProviderAccess(
            api_key_candidate_names=[
                "DEEPSEEK_API_KEY",
                "OPENAI_API_KEY",
                "ATHENA_API_KEY",
            ],
            base_url_candidate_names=[
                "ATHENA_BASE_URL",
                "OPENAI_BASE_URL",
            ],
        ),
        api_key_destination_names={"default": "ATHENA_EVAL_API_KEY"},
        base_url_destination_names={"default": "ATHENA_EVAL_BASE_URL"},
        supported_api_formats=[
            ModelApiFormat.OPENAI_RESPONSES,
            ModelApiFormat.OPENAI_CHAT_COMPLETIONS,
        ],
        default_api_format_by_provider={
            "default": ModelApiFormat.OPENAI_RESPONSES,
        },
    )

    options_model = AthenaOptions
    options: AthenaOptions

    _REMOTE_INSTALL_DIR = "/installed-agent/athena"
    _REMOTE_BIN = "/installed-agent/athena/AthenaEvalCli"
    _TRACE_FILENAME = "athena-trace.json"
    _STDOUT_FILENAME = "athena-stdout.log"

    @classmethod
    @override
    def check_model_credentials(cls, connection, *, kwargs, env, explicit_env=None):
        require_api_key_for_default_endpoint(connection, cls.name())

    @staticmethod
    @override
    def name() -> str:
        return "athena"

    @override
    def get_version_command(self) -> str | None:
        return (
            "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 "
            f"{self._REMOTE_BIN} --version"
        )

    @override
    def parse_version(self, stdout: str) -> str:
        for line in _strip_ansi(stdout).splitlines():
            text = line.strip()
            if text:
                return text
        return "unknown"

    def _resolve_artifacts_dir(self) -> Path:
        raw = self.options.artifacts_dir or os.environ.get("ATHENA_EVAL_ARTIFACTS_DIR")
        return Path(raw).expanduser().resolve() if raw else DEFAULT_ARTIFACTS_DIR

    def _resolved_model_id(self) -> str:
        if not self.model_name:
            raise ValueError("Model name is required for AthenaHarborAgent.")
        if self.skip_model_parsing:
            return self.model_name
        _, model_id = self._parse_model_name(self.model_name)
        return model_id

    def _resolved_protocol(self) -> str:
        if self.options.protocol:
            return self.options.protocol
        if self._model_api_format == ModelApiFormat.OPENAI_CHAT_COMPLETIONS:
            return "ChatCompletions"
        return "Responses"

    def _resolved_base_url(self) -> str:
        access = self.model_connection
        url = (
            access.execution_base_url
            or access.candidate_base_url
            or os.environ.get("ATHENA_BASE_URL")
            or os.environ.get("OPENAI_BASE_URL")
            or "https://api.openai.com/v1"
        )
        return url.rstrip("/")

    @override
    async def install(self, environment: BaseEnvironment) -> None:
        # 1. Detect container architecture so both arm64 and Rosetta amd64 tasks work seamlessly.
        arch_res = await self.exec_as_root(environment, command="uname -m")
        arch_lines = [line.strip().lower() for line in _strip_ansi(arch_res.stdout or "").splitlines() if line.strip()]
        arch = arch_lines[-1] if arch_lines else ""
        if arch in ("aarch64", "arm64"):
            rid = "linux-arm64"
        elif arch in ("x86_64", "amd64"):
            rid = "linux-x64"
        else:
            raise RuntimeError(f"Unsupported container architecture for AthenaEvalCli: {arch!r}")

        artifacts_dir = self._resolve_artifacts_dir()
        tarball = artifacts_dir / f"athena-eval-{rid}.tar.gz"
        if not tarball.is_file():
            raise FileNotFoundError(
                f"Missing prebuilt AthenaEvalCli artifact: {tarball}. "
                "Run `python3 Tools/AgentBench/run_bench.py build-athena` first."
            )

        # 2. Ensure minimal TLS + OpenSSL runtime libraries exist for self-contained .NET 10.
        tls_probe = await self.exec_as_root(
            environment,
            command=(
                "HAS_SSL=0; "
                "if ldconfig -p 2>/dev/null | grep -q 'libssl\\.so'; then HAS_SSL=1; fi; "
                "if [ -f /lib/libssl.so.3 ] || [ -f /usr/lib/libssl.so.3 ]; then HAS_SSL=1; fi; "
                "HAS_CA=0; "
                "if [ -f /etc/ssl/certs/ca-certificates.crt ] || [ -f /etc/pki/tls/certs/ca-bundle.crt ]; then HAS_CA=1; fi; "
                "echo \"HAS_SSL=$HAS_SSL HAS_CA=$HAS_CA\""
            ),
        )
        probe_out = tls_probe.stdout or ""
        has_ssl = "HAS_SSL=1" in probe_out
        has_ca = "HAS_CA=1" in probe_out

        # Prefer offline CA root bundle injection from host/artifacts when only CA certs are missing,
        # avoiding flaky container-side apt-get calls on minimal images (e.g. write-compressor).
        if not has_ca:
            host_ca_candidates = [
                artifacts_dir / "ca-certificates.crt",
                Path("/etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem"),
                Path("/etc/ssl/certs/ca-certificates.crt"),
                Path("/etc/ssl/cert.pem"),
            ]
            local_ca = next((p for p in host_ca_candidates if p.is_file()), None)
            if local_ca is not None:
                remote_ca = f"/tmp/athena-ca-{uuid.uuid4().hex}.crt"
                await environment.upload_file(local_ca, remote_ca)
                await self.exec_as_root(
                    environment,
                    command=(
                        f"set -e; mkdir -p /etc/ssl/certs && "
                        f"mv {shlex.quote(remote_ca)} /etc/ssl/certs/ca-certificates.crt && "
                        f"chmod 644 /etc/ssl/certs/ca-certificates.crt"
                    ),
                )
                has_ca = True

        apt_mirror = resolve_apt_mirror(self.options.apt_mirror)
        if apt_mirror:
            await self.exec_as_root(
                environment,
                command=build_apt_mirror_shell_command(apt_mirror),
            )

        if not has_ssl or not has_ca:
            await self.exec_as_root(
                environment,
                command=(
                    "set -e; "
                    "if command -v apt-get >/dev/null 2>&1; then "
                    "  export DEBIAN_FRONTEND=noninteractive; "
                    "  apt-get update -qq && "
                    "  (apt-get install -y -qq --no-install-recommends ca-certificates libssl3 || "
                    "   apt-get install -y -qq --no-install-recommends ca-certificates libssl1.1); "
                    "elif command -v dnf >/dev/null 2>&1; then "
                    "  dnf install -y -q ca-certificates openssl-libs; "
                    "elif command -v yum >/dev/null 2>&1; then "
                    "  yum install -y -q ca-certificates openssl-libs; "
                    "elif command -v apk >/dev/null 2>&1; then "
                    "  apk add --no-cache ca-certificates libssl3 libgcc libstdc++; "
                    "fi"
                ),
            )

        # 3. Upload and extract the architecture-matched tarball into /installed-agent/athena.
        remote_tar = f"/tmp/athena-eval-{rid}-{uuid.uuid4().hex}.tar.gz"
        await environment.upload_file(tarball, remote_tar)
        await self.exec_as_root(
            environment,
            command=(
                f"set -e; rm -rf {shlex.quote(self._REMOTE_INSTALL_DIR)} && "
                f"mkdir -p {shlex.quote(self._REMOTE_INSTALL_DIR)} && "
                f"tar -xzf {shlex.quote(remote_tar)} -C {shlex.quote(self._REMOTE_INSTALL_DIR)} && "
                f"chmod +x {shlex.quote(self._REMOTE_BIN)} && "
                f"rm -f {shlex.quote(remote_tar)} && "
                f"DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 {shlex.quote(self._REMOTE_BIN)} --version"
            ),
        )

    @override
    @with_prompt_template
    async def run(
        self,
        instruction: str,
        environment: BaseEnvironment,
        context: AgentContext,
    ) -> None:
        model_id = self._resolved_model_id()
        protocol = self._resolved_protocol()
        base_url = self._resolved_base_url()

        access = self.model_connection
        api_key_env_name = access.api_key_destination_name or "ATHENA_EVAL_API_KEY"
        run_env: dict[str, str] = {
            "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT": "1",
            "DOTNET_EnableDiagnostics": "0",
            **access.env,
        }
        if not run_env.get(api_key_env_name):
            fallback_key = (
                os.environ.get("DEEPSEEK_API_KEY")
                or os.environ.get("OPENAI_API_KEY")
                or os.environ.get("ATHENA_API_KEY")
            )
            if fallback_key:
                run_env[api_key_env_name] = fallback_key

        instruction_path = f"/tmp/athena-instruction-{uuid.uuid4().hex}.txt"
        data_dir = f"/tmp/athena-data-{uuid.uuid4().hex}"
        trace_path = (self.environment_logs_dir / self._TRACE_FILENAME).as_posix()
        stdout_path = (self.environment_logs_dir / self._STDOUT_FILENAME).as_posix()
        exit_code_path = (self.environment_logs_dir / "athena-exit-code.txt").as_posix()

        await self._upload_config_text(
            environment,
            content=instruction,
            remote_path=instruction_path,
            filename="instruction.txt",
        )

        cli_args: list[str] = [
            self._REMOTE_BIN,
            "--label",
            self.options.label,
            "--workspace",
            "__ATHENA_PWD__",
            "--prompt-file",
            instruction_path,
            "--data-dir",
            data_dir,
            "--out-trace",
            trace_path,
            "--provider-id",
            "harbor-eval",
            "--provider-name",
            access.provider or "EvalProvider",
            "--provider-url",
            base_url,
            "--protocol",
            protocol,
            "--api-key-env",
            api_key_env_name,
            "--model",
            model_id,
            "--approval-mode",
            self.options.approval_mode,
            "--sandbox-unrestricted-fs",
            "true",
            "--timeout",
            str(self.options.timeout_sec),
        ]

        if self.options.reasoning_effort:
            cli_args.extend(["--main-effort", self.options.reasoning_effort])
        if self.options.ptc is not None:
            cli_args.extend(["--ptc", str(self.options.ptc).lower()])
        if self.options.subagents is not None:
            cli_args.extend(["--subagents", str(self.options.subagents).lower()])
        if self.options.skills is not None:
            cli_args.extend(["--skills", str(self.options.skills).lower()])
        if self.options.max_parallel is not None:
            cli_args.extend(["--max-parallel", str(self.options.max_parallel)])
        if self.options.office_mode:
            cli_args.extend(["--office-mode", self.options.office_mode])

        quoted_cmd = " ".join(
            '"$(pwd)"' if arg == "__ATHENA_PWD__" else shlex.quote(arg)
            for arg in cli_args
        )

        try:
            await self.exec_as_agent(
                environment,
                command=(
                    f"mkdir -p {shlex.quote(self.environment_logs_dir.as_posix())} "
                    f"{shlex.quote(data_dir)} && "
                    "set +e; "
                    f"{quoted_cmd} > {shlex.quote(stdout_path)} 2>&1; "
                    "EC=$?; "
                    f"echo \"$EC\" > {shlex.quote(exit_code_path)}; "
                    f"cat {shlex.quote(stdout_path)}; "
                    f"if [ ! -f {shlex.quote(trace_path)} ] && [ \"$EC\" -ne 0 ]; then exit \"$EC\"; fi; "
                    "exit 0"
                ),
                env=run_env,
            )
        finally:
            try:
                await self.exec_as_root(
                    environment,
                    command=(
                        f"rm -rf {shlex.quote(instruction_path)} {shlex.quote(data_dir)}"
                    ),
                    timeout_sec=30,
                )
            except Exception:
                pass

    @override
    def populate_context_post_run(self, context: AgentContext) -> None:
        trace_file = self.logs_dir / self._TRACE_FILENAME
        if not trace_file.is_file():
            return
        try:
            data: dict[str, Any] = json.loads(trace_file.read_text(encoding="utf-8"))
        except Exception as exc:
            self.logger.warning("Failed to parse %s: %s", trace_file, exc)
            return

        if isinstance(data.get("inputTokens"), int):
            context.n_input_tokens = data["inputTokens"]
        if isinstance(data.get("cachedInputTokens"), int):
            context.n_cache_tokens = data["cachedInputTokens"]
        if isinstance(data.get("outputTokens"), int):
            context.n_output_tokens = data["outputTokens"]

        meta = dict(context.metadata or {})
        meta["athena"] = {
            "label": data.get("label"),
            "protocol": data.get("protocol"),
            "model": data.get("model"),
            "resolvedMainEffort": data.get("resolvedMainEffort"),
            "succeeded": data.get("succeeded"),
            "timedOut": data.get("timedOut"),
            "failure": data.get("failure"),
            "exception": data.get("exception"),
            "wallMs": data.get("wallMs"),
            "ttftMs": data.get("ttftMs"),
            "modelRounds": data.get("modelRounds"),
            "toolCallsTotal": data.get("toolCallsTotal"),
            "toolCallsFailed": data.get("toolCallsFailed"),
            "toolCallCounts": data.get("toolCallCounts"),
            "cacheHitRate": data.get("cacheHitRate"),
            "ptcEnabled": data.get("ptcEnabled"),
            "subAgentsEnabled": data.get("subAgentsEnabled"),
            "skillsEnabled": data.get("skillsEnabled"),
            "maxParallelToolCalls": data.get("maxParallelToolCalls"),
            "modelToolOverlapMs": data.get("modelToolOverlapMs"),
            "peakConcurrentTools": data.get("peakConcurrentTools"),
            "providerRetries": data.get("providerRetries"),
        }
        context.metadata = meta
