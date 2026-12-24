from __future__ import annotations

import os
import shlex
import uuid
from pathlib import Path
from typing import override

from pydantic import Field

from harbor.agents.installed.codex import Codex, CodexOptions
from harbor.environments.base import BaseEnvironment

from adapters._apt_mirror import build_apt_mirror_shell_command, resolve_apt_mirror


DEFAULT_ARTIFACTS_DIR = Path(__file__).resolve().parent.parent / ".artifacts"


class CodexOfflineOptions(CodexOptions):
    artifacts_dir: str | None = Field(
        default=None,
        description="Directory containing pre-staged codex-linux-{x64,arm64}.tar.gz static binaries.",
    )
    apt_mirror: str | None = Field(
        default=None,
        description="Optional Debian/Ubuntu APT mirror base URL (e.g. http://mirrors.tuna.tsinghua.edu.cn).",
    )


class CodexOfflineHarborAgent(Codex):
    """Harbor Codex adapter that injects a pre-staged static-pie Codex CLI binary offline.

    Inherits 100% of Harbor's official Codex execution, config.toml generation,
    ATIF trajectory conversion, and token accounting, overriding only `install()`
    to eliminate flaky container-side `apt-get`, `nvm`, and `npm` downloads.
    """

    options_model = CodexOfflineOptions
    options: CodexOfflineOptions

    _REMOTE_INSTALL_DIR = "/installed-agent/codex"

    @staticmethod
    @override
    def name() -> str:
        return "codex"

    def _resolve_artifacts_dir(self) -> Path:
        raw = self.options.artifacts_dir or os.environ.get("ATHENA_EVAL_ARTIFACTS_DIR")
        return Path(raw).expanduser().resolve() if raw else DEFAULT_ARTIFACTS_DIR

    @override
    async def install(self, environment: BaseEnvironment) -> None:
        if await self.is_requested_version_installed(environment):
            self.logger.debug("Codex is already available at the requested version")
            return

        arch_res = await self.exec_as_root(environment, command="uname -m")
        arch = (arch_res.stdout or "").strip().splitlines()[-1].strip().lower()
        if arch in ("x86_64", "amd64"):
            rid = "linux-x64"
        elif arch in ("aarch64", "arm64"):
            rid = "linux-arm64"
        else:
            self.logger.warning(
                "Unsupported arch %r for offline Codex; falling back to upstream online install",
                arch,
            )
            await super().install(environment)
            return

        tarball = self._resolve_artifacts_dir() / f"codex-{rid}.tar.gz"
        if not tarball.is_file():
            self.logger.warning(
                "Offline Codex artifact %s not found; falling back to upstream online install",
                tarball,
            )
            await super().install(environment)
            return

        remote_tar = f"/tmp/codex-{rid}-{uuid.uuid4().hex}.tar.gz"
        await environment.upload_file(tarball, remote_tar)
        await self.exec_as_root(
            environment,
            command=(
                f"set -e; rm -rf {shlex.quote(self._REMOTE_INSTALL_DIR)} && "
                f"mkdir -p {shlex.quote(self._REMOTE_INSTALL_DIR)} /usr/local/bin && "
                f"tar -xzf {shlex.quote(remote_tar)} -C {shlex.quote(self._REMOTE_INSTALL_DIR)} && "
                f"chmod +x {shlex.quote(self._REMOTE_INSTALL_DIR)}/codex && "
                f"ln -sf {shlex.quote(self._REMOTE_INSTALL_DIR)}/codex /usr/local/bin/codex && "
                f"if [ -f {shlex.quote(self._REMOTE_INSTALL_DIR)}/rg ]; then "
                f"  chmod +x {shlex.quote(self._REMOTE_INSTALL_DIR)}/rg; "
                f"  if ! command -v rg >/dev/null 2>&1; then "
                f"    ln -sf {shlex.quote(self._REMOTE_INSTALL_DIR)}/rg /usr/local/bin/rg; "
                f"  fi; "
                f"fi && "
                f"if [ ! -f /etc/ssl/certs/ca-certificates.crt ] && "
                f"   [ ! -f /etc/pki/tls/certs/ca-bundle.crt ] && "
                f"   [ -f {shlex.quote(self._REMOTE_INSTALL_DIR)}/ca-certificates.crt ]; then "
                f"  mkdir -p /etc/ssl/certs && "
                f"  cp {shlex.quote(self._REMOTE_INSTALL_DIR)}/ca-certificates.crt /etc/ssl/certs/ca-certificates.crt && "
                f"  chmod 644 /etc/ssl/certs/ca-certificates.crt; "
                f"fi && "
                f"rm -f {shlex.quote(remote_tar)} && "
                f"/usr/local/bin/codex --version"
            ),
        )

        apt_mirror = resolve_apt_mirror(self.options.apt_mirror)
        if apt_mirror:
            await self.exec_as_root(
                environment,
                command=build_apt_mirror_shell_command(apt_mirror),
            )
