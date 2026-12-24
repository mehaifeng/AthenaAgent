from __future__ import annotations

import os
import re
import shlex
import uuid
from pathlib import Path
from typing import override

from pydantic import Field

from harbor.agents.installed.claude_code import ClaudeCode, ClaudeCodeOptions
from harbor.environments.base import BaseEnvironment

from adapters._apt_mirror import build_apt_mirror_shell_command, resolve_apt_mirror


_ANSI_RE = re.compile(r"\x1b\[[0-9;?]*[a-zA-Z]")


def _strip_ansi(text: str) -> str:
    return _ANSI_RE.sub("", text)


DEFAULT_ARTIFACTS_DIR = Path(__file__).resolve().parent.parent / ".artifacts"


class ClaudeCodeOfflineOptions(ClaudeCodeOptions):
    binary_mount_dir: str | None = Field(
        default="/opt/bench-cache/claude-bin",
        description="Read-only bind-mounted directory inside container containing `claude` binary and optional `ca-certificates.crt`.",
    )
    artifacts_dir: str | None = Field(
        default=None,
        description="Fallback host directory containing pre-staged claude-linux-{x64,arm64}.tar.gz.",
    )
    apt_mirror: str | None = Field(
        default=None,
        description="Optional Debian/Ubuntu APT mirror base URL (e.g. https://mirrors.cloud.tencent.com).",
    )


class ClaudeCodeOfflineHarborAgent(ClaudeCode):
    """Harbor Claude Code adapter that injects the host's native Claude Code CLI offline.

    Inherits 100% of Harbor's official Claude Code execution (`--permission-mode=bypassPermissions`,
    `IS_SANDBOX=1`, `--output-format=stream-json --print`), ATIF trajectory conversion, and token
    accounting, overriding only `install()` and `parse_version()` to eliminate flaky/slow
    container-side downloads and ANSI escape glitches.
    """

    options_model = ClaudeCodeOfflineOptions
    options: ClaudeCodeOfflineOptions

    _REMOTE_INSTALL_DIR = "/installed-agent/claude-code"

    @staticmethod
    @override
    def name() -> str:
        return "claude-code"

    @override
    def parse_version(self, stdout: str) -> str:
        return super().parse_version(_strip_ansi(stdout))

    def _resolve_artifacts_dir(self) -> Path:
        raw = self.options.artifacts_dir or os.environ.get("ATHENA_EVAL_ARTIFACTS_DIR")
        return Path(raw).expanduser().resolve() if raw else DEFAULT_ARTIFACTS_DIR

    @override
    async def install(self, environment: BaseEnvironment) -> None:
        mount_dir = (self.options.binary_mount_dir or "").strip()
        installed = False

        # 1. Fast zero-copy path: bind-mounted host binary inside container (read-only).
        if mount_dir:
            q_mount = shlex.quote(mount_dir)
            probe = await self.exec_as_root(
                environment,
                command=(
                    f"if [ -x {q_mount}/claude ]; then "
                    f"  mkdir -p /usr/local/bin \"$HOME/.local/bin\" && "
                    f"  ln -sf {q_mount}/claude /usr/local/bin/claude && "
                    f"  ln -sf {q_mount}/claude \"$HOME/.local/bin/claude\" && "
                    f"  echo MOUNT_OK; "
                    f"else echo MOUNT_MISS; fi"
                ),
            )
            if "MOUNT_OK" in (probe.stdout or ""):
                installed = True

        # 2. Fallback: upload pre-staged tarball from host artifacts_dir.
        if not installed:
            if await self.is_requested_version_installed(environment):
                installed = True
            else:
                arch_res = await self.exec_as_root(environment, command="uname -m")
                arch_lines = [
                    line.strip().lower()
                    for line in _strip_ansi(arch_res.stdout or "").splitlines()
                    if line.strip()
                ]
                arch = arch_lines[-1] if arch_lines else ""
                if arch in ("x86_64", "amd64"):
                    rid = "linux-x64"
                elif arch in ("aarch64", "arm64"):
                    rid = "linux-arm64"
                else:
                    rid = ""

                tarball = self._resolve_artifacts_dir() / f"claude-{rid}.tar.gz" if rid else None
                if tarball and tarball.is_file():
                    remote_tar = f"/tmp/claude-{rid}-{uuid.uuid4().hex}.tar.gz"
                    await environment.upload_file(tarball, remote_tar)
                    q_dir = shlex.quote(self._REMOTE_INSTALL_DIR)
                    q_tar = shlex.quote(remote_tar)
                    await self.exec_as_root(
                        environment,
                        command=(
                            f"set -e; rm -rf {q_dir} && mkdir -p {q_dir} /usr/local/bin \"$HOME/.local/bin\" && "
                            f"tar -xzf {q_tar} -C {q_dir} && chmod +x {q_dir}/claude && "
                            f"ln -sf {q_dir}/claude /usr/local/bin/claude && "
                            f"ln -sf {q_dir}/claude \"$HOME/.local/bin/claude\" && "
                            f"rm -f {q_tar}"
                        ),
                    )
                    installed = True
                else:
                    self.logger.warning(
                        "Offline Claude binary unavailable (mount=%r, tarball=%r); falling back to upstream online install",
                        mount_dir,
                        tarball,
                    )
                    await super().install(environment)
                    installed = True

        # 3. Ensure CA certificate bundle exists offline so TLS works on minimal images.
        ca_probe = await self.exec_as_root(
            environment,
            command=(
                "if [ -f /etc/ssl/certs/ca-certificates.crt ] || [ -f /etc/pki/tls/certs/ca-bundle.crt ]; then "
                "  echo HAS_CA=1; "
                "else echo HAS_CA=0; fi"
            ),
        )
        if "HAS_CA=0" in (ca_probe.stdout or ""):
            copied_from_mount = False
            if mount_dir:
                q_mount = shlex.quote(mount_dir)
                r = await self.exec_as_root(
                    environment,
                    command=(
                        f"if [ -f {q_mount}/ca-certificates.crt ]; then "
                        f"  mkdir -p /etc/ssl/certs && "
                        f"  cp {q_mount}/ca-certificates.crt /etc/ssl/certs/ca-certificates.crt && "
                        f"  chmod 644 /etc/ssl/certs/ca-certificates.crt && echo CA_COPIED; "
                        f"fi"
                    ),
                )
                copied_from_mount = "CA_COPIED" in (r.stdout or "")
            if not copied_from_mount:
                host_ca_candidates = [
                    self._resolve_artifacts_dir() / "ca-certificates.crt",
                    Path("/etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem"),
                    Path("/etc/ssl/certs/ca-certificates.crt"),
                    Path("/etc/ssl/cert.pem"),
                ]
                local_ca = next((p for p in host_ca_candidates if p.is_file()), None)
                if local_ca is not None:
                    remote_ca = f"/tmp/claude-ca-{uuid.uuid4().hex}.crt"
                    await environment.upload_file(local_ca, remote_ca)
                    await self.exec_as_root(
                        environment,
                        command=(
                            f"set -e; mkdir -p /etc/ssl/certs && "
                            f"mv {shlex.quote(remote_ca)} /etc/ssl/certs/ca-certificates.crt && "
                            f"chmod 644 /etc/ssl/certs/ca-certificates.crt"
                        ),
                    )

        # 4. Symmetrically configure domestic APT mirror when requested.
        apt_mirror = resolve_apt_mirror(self.options.apt_mirror)
        if apt_mirror:
            await self.exec_as_root(
                environment,
                command=build_apt_mirror_shell_command(apt_mirror),
            )

        # 5. Verify binary executes cleanly in container (also catches glibc/arch issues early).
        await self.exec_as_agent(
            environment,
            command='export PATH="$HOME/.local/bin:/usr/local/bin:$PATH"; claude --version',
        )
