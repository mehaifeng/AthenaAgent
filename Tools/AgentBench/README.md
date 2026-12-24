# AthenaAgent 容器化公开基准与三维度对比评测套件（AgentBench）

本目录基于 **Harbor**（Terminal-Bench 官方评测框架）与 **Docker / Colima**，将 AthenaAgent 接入业界公开容器化基准（Terminal-Bench 2.0/2.1、SWE-bench Verified 等），并统一打通三类核心对比：

1. **跨框架横向 PK（同公开题 + 同底层模型）**：Athena vs Codex CLI（并支持一键扩展 Claude Code、Antigravity CLI、OpenCode 等 Harbor 内置或自定义 Agent）。
2. **纵向版本 / 开关消融对比（改前 vs 改后）**：固化无秘钥基线 JSON（`baselines/`），自动计算 `Δ 通过率 / Δ 得分 / Δ 耗时 / Δ Token` 以及逐题 `Fixed / Regressed` 清单。
3. **横向多模型 / Effort 矩阵对比**：固定框架下同时横评多模型与不同 `reasoning.effort` 档位；同时兼容导入并对比项目内现有的 `BrowserUseBench` 与 `DesktopUseBench` scorecard。

---

## 目录结构

```text
Tools/AgentBench/
├── adapters/
│   └── athena_harbor_agent.py  # Harbor BaseInstalledAgent：按容器架构(arm64/x64)注入 AthenaEvalCli 并回填 trace
├── configs/
│   └── codex-deepseek.toml     # 无秘钥 Codex 容器配置参考（DeepSeek Responses API）
├── run_bench.py                # 统一入口：build-athena / run / save-baseline / compare
├── compare_bench.py            # 归一化解析器与 3 维 Markdown/JSON 对比报告生成器
├── baselines/                  # 固化的无秘钥历史基线 scorecard JSON
├── .artifacts/                 # (gitignored) 交叉发布的 linux-arm64 / linux-x64 AthenaEvalCli 产物
├── jobs/                       # (gitignored) Harbor 原始容器 trial 日志与轨迹
└── reports/                    # (gitignored) 生成的 Markdown / JSON 对比报告
```

---

## 0. 环境准备（macOS Apple Silicon）

1. **容器运行时自动启停（Colima + Apple VZ + Rosetta 双架构）**：
   - `run_bench.py run` 与 `build-athena --verify` **默认会在运行前自动启动 Colima 虚拟机，并在结束后（含异常/中断）自动执行 `colima stop` 释放约 6 GB 内存**；
   - 若连续跑多批任务不想反复开关机，可显式加上 `--keep-vm`，全部结束后手动执行 `colima stop`；
   - 首次初始化（或重置后）如需手工配置：
     ```bash
     colima start --arch aarch64 --vm-type vz --vz-rosetta --cpu 4 --memory 6 --disk 25 --dns 8.8.8.8 --dns 1.1.1.1
     docker info
     ```
   > 若宿主机使用代理/VPN 且 `docker compose` 自定义网络出现 DNS 解析失败，请在 `~/.colima/default/colima.yaml` 的 `docker:` 段添加 `dns: [8.8.8.8, 1.1.1.1]` 后执行 `colima restart`。需要清理磁盘镜像时可运行 `docker system prune -a -f`。

2. **编译并打包 AthenaEvalCli Linux 容器产物**（每次改动 Athena 主代码后重新执行一次即可）：
   ```bash
   python3 Tools/AgentBench/run_bench.py build-athena --verify
   ```

3. **凭据说明（零秘钥落盘）**：
   - `run_bench.py` 默认只读读取本机 `bin/Debug/net10.0/AthenaData/config.json` 中对应 `--provider` 的 `BaseUrl` 与 `ApiKey`，仅在内存中通过环境变量传入子进程，**绝不写入仓库、配置、日志或报告**。
   - 也可通过环境变量显式指定：`DEEPSEEK_API_KEY=...` 配合 `--api-key-env DEEPSEEK_API_KEY --base-url https://api.deepseek.com/v1`。
   - 若需在宿主机终端手工运行 Codex + DeepSeek，本机已配置独立 profile（不改动日常默认配置）：
     ```bash
     DEEPSEEK_API_KEY="<your-key>" codex -p deepseek
     ```

---

## 1. 跨框架横向 PK（Athena vs Codex，同模型同题）

### 快速验证流水线（1 题）
```bash
python3 Tools/AgentBench/run_bench.py run \
  --dataset harbor/hello-world \
  --agents athena,codex \
  --models deepseek-flash \
  --provider Deepseek \
  --protocol Responses \
  --n-concurrent 1 \
  --tag smoke-hello-world
```

### Terminal-Bench 公开基准对照（推荐从 `terminal-bench-sample@2.0` 起步）
```bash
# 先跑官方精选 10 题样本中的前 3–5 题快速摸底（严格同模型 + 同任务超时）
python3 Tools/AgentBench/run_bench.py run \
  --dataset terminal-bench-sample@2.0 \
  --n-tasks 3 \
  --agents athena,codex \
  --models deepseek-flash \
  --provider Deepseek \
  --protocol Responses \
  --n-concurrent 2 \
  --tag tb2-sample3-athena-vs-codex

# 按题目名精确对比指定任务（支持多次 -i）
python3 Tools/AgentBench/run_bench.py run \
  --dataset terminal-bench@2.0 \
  -i "fix-*" -i "git-*" \
  --agents athena,codex \
  --models deepseek-flash \
  --tag tb2-selected-athena-vs-codex

# 后续加入 Claude Code / Antigravity CLI / OpenCode：直接追加到 --agents
# --agents athena,codex,claude-code,antigravity-cli
```

> 公平超时控制：`AthenaHarborAgent` 内部默认上限设为 `7200s`，统一由 Harbor 按各任务 `task.toml` 超时及 `--agent-timeout-multiplier` 同步约束所有 Agent，避免单一框架被提前截断。

---

## 2. 纵向版本迭代 / 特性消融对比（Before vs After）

1. **固化基线**（支持 Harbor Job 目录、归一化 JSON、以及现有的 `BrowserUseBench`/`DesktopUseBench` scorecard JSON）：
   ```bash
   python3 Tools/AgentBench/run_bench.py save-baseline \
     Tools/AgentBench/jobs/<campaign>/athena__deepseek-flash \
     --name v1.13.3-tb-cpu5-deepseek-flash
   ```

2. **改完代码（或切开关，如 `--athena-ptc true` / `--protocol ChatCompletions`）后重新运行并自动 Diff 基线**：
   ```bash
   python3 Tools/AgentBench/run_bench.py build-athena
   python3 Tools/AgentBench/run_bench.py run \
     --dataset terminal-bench/terminal-bench-cpu-only \
     --n-tasks 5 \
     --agents athena \
     --models deepseek-flash \
     --athena-ptc true \
     --baseline Tools/AgentBench/baselines/v1.13.3-tb-cpu5-deepseek-flash.json \
     --tag ab-ptc-on-vs-baseline
   ```

3. **对比任意历史结果（含 `BrowserUseBench` / `DesktopUseBench` 现有 scorecard）**：
   ```bash
   python3 Tools/AgentBench/run_bench.py compare \
     "Before=Tools/BrowserUseBench/out/scorecard_before.json" \
     "After=Tools/BrowserUseBench/out/scorecard_after.json" \
     --baseline Tools/BrowserUseBench/out/scorecard_before.json \
     --out-md Tools/AgentBench/reports/browser-diff.md
   ```

---

## 3. 横向多模型 / Effort 矩阵对比

```bash
python3 Tools/AgentBench/run_bench.py run \
  --dataset terminal-bench/terminal-bench-cpu-only \
  --n-tasks 5 \
  --agents athena,codex \
  --models deepseek-flash,deepseek-v4-pro \
  --provider Deepseek \
  --n-concurrent 2 \
  --tag matrix-models-tb5
```

---

## 常用公开数据集速查（Harbor Registry）

| 数据集标识 | 题数 | 说明 |
| :--- | :---: | :--- |
| `harbor/hello-world` | 1 | 极速端到端容器验证 |
| `terminal-bench-sample@2.0` | 10 | **推荐起步**：Terminal-Bench 2.0 官方精选 10 题样本（单题 5–15 分钟级） |
| `terminal-bench@2.0` | 89 | Terminal-Bench 2.0 完整公开基准 |
| `terminal-bench/terminal-bench-cpu-only` | 63 | Terminal-Bench 2.1 无 GPU 依赖子集（注意：部分研究级任务单题原生超时为 8 小时，建议配合 `--agent-timeout-multiplier` 控制预算） |
| `terminal-bench/terminal-bench-2-1` | 89 | Terminal-Bench 2.1 全量 |
| `NovitaAI/tb21-code-debug` | 32 | Terminal-Bench 2.1 编程与排错子集 |
| `NovitaAI/tb21-file-recovery` | 9 | Terminal-Bench 2.1 文件与数据操作子集 |
| `swe-bench/swe-bench-verified` | 500 | SWE-bench Verified 全量（配合 `-l` / `-i` 抽题） |

可用 `harbor dataset list` 查看更多公开数据集，或用 `harbor view Tools/AgentBench/jobs/<campaign>` 启动网页回放轨迹。
