from __future__ import annotations

import os
import shlex


def resolve_apt_mirror(option_value: str | None) -> str | None:
    raw = option_value or os.environ.get("ATHENA_BENCH_APT_MIRROR")
    if not raw:
        return None
    cleaned = raw.strip().rstrip("/")
    return cleaned or None


def build_apt_mirror_shell_command(mirror_base: str) -> str:
    """Return an idempotent root shell command rewriting official Debian/Ubuntu APT sources
    and pre-installing cached official uv/uvx binaries when mounted under /opt/bench-cache/uv-dist."""
    mirror_q = shlex.quote(mirror_base)
    return (
        f"MIRROR={mirror_q}; "
        "if [ -d /etc/apt/apt.conf.d ]; then "
        "  printf 'Acquire::ForceIPv4 \"true\";\\nAcquire::http::Timeout \"20\";\\nAcquire::https::Timeout \"20\";\\nAcquire::Retries \"2\";\\n' "
        "    > /etc/apt/apt.conf.d/99force-ipv4 || true; "
        "  if [ -f /etc/ssl/certs/ca-certificates.crt ]; then "
        "    printf 'Acquire::https::CaInfo \"/etc/ssl/certs/ca-certificates.crt\";\\n' >> /etc/apt/apt.conf.d/99force-ipv4 || true; "
        "  fi; "
        "fi; "
        "CODENAME=$(. /etc/os-release 2>/dev/null && printf '%s' \"${VERSION_CODENAME:-}\" || true); "
        "for f in /etc/apt/sources.list /etc/apt/sources.list.d/*.list /etc/apt/sources.list.d/*.sources; do "
        "  if [ -f \"$f\" ]; then "
        "    case \"$CODENAME\" in "
        "      bullseye|buster|stretch) "
        "        sed -i -E "
        "          -e \"s#https?://deb\\.debian\\.org/debian([[:space:]]|$)#${MIRROR}/debian\\1#g\" "
        "          -e \"s#https?://(archive|security)\\.ubuntu\\.com#${MIRROR}#g\" "
        "          -e \"s#https?://mirrors\\.aliyun\\.com#${MIRROR}#g\" "
        "          \"$f\" || true ;; "
        "      *) "
        "        sed -i -E "
        "          -e \"s#https?://(deb|security)\\.debian\\.org#${MIRROR}#g\" "
        "          -e \"s#https?://(archive|security)\\.ubuntu\\.com#${MIRROR}#g\" "
        "          -e \"s#https?://mirrors\\.aliyun\\.com#${MIRROR}#g\" "
        "          \"$f\" || true ;; "
        "    esac; "
        "  fi; "
        "done; "
        "ARCH=$(uname -m); "
        "UV_TAR=''; "
        "if [ \"$ARCH\" = 'x86_64' ] || [ \"$ARCH\" = 'amd64' ]; then "
        "  if [ -f /opt/bench-cache/uv-dist/uv-x86_64-unknown-linux-gnu.tar.gz ]; then "
        "    UV_TAR=/opt/bench-cache/uv-dist/uv-x86_64-unknown-linux-gnu.tar.gz; "
        "  elif [ -f /opt/bench-cache/uv-dist/uv-x86_64-unknown-linux-musl.tar.gz ]; then "
        "    UV_TAR=/opt/bench-cache/uv-dist/uv-x86_64-unknown-linux-musl.tar.gz; "
        "  fi; "
        "fi; "
        "if [ -n \"$UV_TAR\" ] && [ ! -x /root/.local/bin/uvx ]; then "
        "  TMP_UV=$(mktemp -d); "
        "  if tar -xzf \"$UV_TAR\" -C \"$TMP_UV\"; then "
        "    mkdir -p /root/.local/bin && "
        "    find \"$TMP_UV\" -maxdepth 2 -type f \\( -name uv -o -name uvx \\) -exec cp {} /root/.local/bin/ \\; && "
        "    chmod +x /root/.local/bin/uv /root/.local/bin/uvx && "
        "    printf '#!/bin/sh\\ncase \":${PATH}:\" in *:\"$HOME/.local/bin\":*) ;; *) export PATH=\"$HOME/.local/bin:$PATH\" ;; esac\\n' > /root/.local/bin/env && "
        "    chmod +x /root/.local/bin/env; "
        "  fi; "
        "  rm -rf \"$TMP_UV\"; "
        "fi"
    )
