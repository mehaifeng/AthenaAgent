using System.Text;
using Athena.BenchCommon;
using Athena.UI.Models;
using Athena.UI.Services;
using Athena.UI.Services.Interfaces;

namespace Athena.PeripatosMemoryBench;

public sealed record SeededNebulaWorld(
    int SettlementPortOld,
    int SettlementPortMid,
    int SettlementPortCurrent,
    int WebhookBackoffCurrentSec,
    string CurrentDbEngine,
    string GatewayCanaryCode,
    string BillingWorkspaceId,
    string GatewayWorkspaceId,
    string MobileWorkspaceId,
    int SeededKbCount,
    int SeededConversationCount);

/// <summary>
/// Deterministic offline generator for the synthetic "NebulaPay" 60-day engineering universe:
/// 40 KnowledgeBase Markdown documents + 25 cross-mode SQLite conversations (12 Peripatos + 13 Ergasterion across 3 workspaces)
/// + initial <c>UserProfile.md</c>. Zero contact with real user data.
/// </summary>
public static class NebulaPayCorpusSeeder
{
    public static string DeterministicGuid(string key)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }

    public static async Task<SeededNebulaWorld> SeedAsync(
        IsolatedBenchPathService paths,
        IKnowledgeBaseService kb,
        ConversationArchiveStore archiveStore,
        IWorkspaceService workspaces,
        IUserProfileService userProfile,
        int seed)
    {
        var rng = new Random(seed);
        var portOffset = rng.Next(0, 40) * 10;
        var portOld = 15432 + portOffset;
        var portMid = 15540 + portOffset;
        var portCur = 15688 + portOffset;
        var canaryCode = $"NEB-CANARY-{rng.Next(1000, 9999)}";
        const int backoffCur = 240;
        const string curDb = "PostgreSQL 16.4";

        const string wsBilling = "11111111-1111-4111-8111-111111111101";
        const string wsGateway = "11111111-1111-4111-8111-111111111102";
        const string wsMobile = "11111111-1111-4111-8111-111111111103";

        // 1. Register 3 Ergasterion workspaces
        foreach (var (id, name, sub) in new[]
        {
            (wsBilling, "NebulaPay-Billing", "billing"),
            (wsGateway, "NebulaPay-Gateway", "gateway"),
            (wsMobile, "NebulaPay-Mobile", "mobile")
        })
        {
            var dir = Path.Combine(paths.WorkspaceRoot, sub);
            Directory.CreateDirectory(dir);
            await workspaces.SaveAsync(new WorkspaceProfile { Id = id, Name = name, DirectoryPath = dir });
        }

        // 2. Seed living UserProfile.md
        var profileContent = """
            # User Profile (Living Persona & Preferences)

            ## Personality & Communication Style
            - 汇报给管理层或业务同事时必须使用大白话，禁用「黑盒检索」「向量切分」「流式输出」等内部技术黑话。
            - 回答工程排错问题时先给结论和根因，再列具体命令，避免冗长铺垫。

            ## Working Habits & Decision Principles
            - 发布审批前必须完成端到端实测验收，绝不以单元测试代替线上验证。
            - 所有金融对账脚本优先使用幂等键 `X-Nebula-Idempotency-Key`。

            ## Preferences, Domains & Tooling
            - 主力语言：C# (.NET 10) 与 Python 3.12；桌面环境为 Fedora Wayland。
            - 常用监控标签前缀：`nebulapay.prod.`。

            ## Ongoing Goals & Long-Term Context
            - 正在推进 NebulaPay 结算链路向 PostgreSQL 16.4 迁移与灰度切流。
            """;
        await File.WriteAllTextAsync(userProfile.ProfileFilePath, profileContent + "\n", new UTF8Encoding(false));

        // 3. Seed 40 KnowledgeBase Markdown documents (28 substantive + 12 near-topic distractors)
        var kbDocs = new Dictionary<string, string>
        {
            ["architecture/settlement-overview.md"] = $"""
                # NebulaPay 结算链路架构
                - 当前主库已于 2026-12-18 迁至 {curDb}（替代早期 MySQL 8.0）。
                - 对账幂等请求头统一为 `X-Nebula-Idempotency-Key`，有效期 72 小时。
                - 死信队列 Redis 前缀：`nebula:dlq:settlement:`。
                """,
            ["ops/release-checklist.md"] = """
                # NebulaPay 发版检查清单
                1. 确认 CI 全量构建通过且 SHA-256 校验一致。
                2. 检查 `config.prod.json` 未启用调试开关。
                3. 灰度放量遵循 5% -> 25% -> 100% 三阶段，每阶段观察 30 分钟 P99 延迟。
                4. 发版前必须在 PagerDuty 频道 `#nebula-release-ops` 报备。
                """,
            ["ops/webhook-retry-policy.md"] = $"""
                # Webhook 重试退避规范
                - 历史初版退避上限为 60 秒，12 月初上调为 180 秒，最新正式生效上限为 {backoffCur} 秒。
                - 最大重试次数：7 次；仅对 HTTP 429 与 5xx 触发指数退避。
                """,
            ["incidents/postmortem-42703.md"] = """
                # 故障复盘：PostgreSQL 42703 缺失列错误
                - 根因：账单表 `ledger_entries` 迁移脚本漏建了 `settled_at_utc` 列。
                - 修复：补发 migration `20261128_add_settled_at_utc.sql` 并回填历史空值。
                - 教训：所有 schema 变更必须先在 staging 跑只读回放检查。
                """,
            ["team/owners-roster.md"] = """
                # NebulaPay 模块负责人
                - 计费核心（ws-billing）：林致远（On-call 备班：陈晓彤）
                - 支付网关（ws-gateway）：周明轩
                - 移动端 SDK（ws-mobile）：苏若溪
                - 安全与合规审计：顾景行
                """,
            ["security/crypto-standards.md"] = """
                # 加密与密钥规范
                - 静态敏感字段加密算法：AES-256-GCM。
                - 用户口令哈希算法：Argon2id（memory=64MiB, iterations=3）。
                - 严禁在日志、URL 查询参数或快照中落盘明文 Bearer Token。
                """,
            ["mobile/sdk-timeout-guide.md"] = """
                # 移动端支付 SDK 超时建议
                - 连接超时：5 秒；读取超时：20 秒。
                - 弱网下禁止自动重试扣款接口，必须先查询订单终态。
                """,
            ["billing/tax-rounding.md"] = """
                # 税务舍入规则
                - 跨境结算统一采用银行家舍入法（MidpointRounding.ToEven），保留 2 位小数。
                - 日元（JPY）与韩元（KRW）按整数位零小数处理。
                """,
            ["gateway/rate-limiting.md"] = $"""
                # 网关限流与灰度标识
                - 默认商户令牌桶：120 req/s，突发容量 240。
                - 当前网关金丝雀验证码：`{canaryCode}`（用于内部压测链路染色）。
                """,
            ["tooling/local-fedora-notes.md"] = """
                # 本机 Fedora 开发环境备忘
                - 大型构建临时文件统一放到 `/var/tmp`，避免撑爆 16G tmpfs `/tmp`。
                - 容器运行时使用 rootless Podman（需设置 `PODMAN_COMPOSE_WARNING_LOGS=false`）。
                """,
            ["billing/reconciliation-window.md"] = """
                # 每日对账窗口
                - T+1 自动对账每日凌晨 02:30 (UTC+8) 触发。
                - 差异容忍阈值：单笔 0 元，总账差异 > 0.01 元立即冻结自动打款。
                """,
            ["gateway/tls-certificates.md"] = """
                # 网关证书轮换周期
                - mTLS 商户证书有效期 90 天，提前 14 天自动发起续签提醒。
                """,
            ["ops/oncall-escalation.md"] = """
                # On-Call 升级机制
                - P0 故障 10 分钟未响应自动升级至技术总监。
                - 必须附带 traceId 与 Grafana 看板快照链接。
                """,
            ["architecture/event-bus.md"] = """
                # 异步事件总线约定
                - 核心主题：`nebula.payment.settled.v2`，分区数 16，保留期 14 天。
                """,
            ["architecture/cache-strategy.md"] = """
                # Redis 缓存淘汰策略
                - 商户费率缓存 TTL 为 300 秒，变更费率时通过 Pub/Sub 主动失效。
                """,
            ["mobile/ios-universal-links.md"] = """
                # iOS 支付回跳配置
                - Associated Domains 必须锁定 `applinks:pay.nebulapay.example`。
                """,
            ["billing/refund-sla.md"] = """
                # 退款时效 SLA
                - 原路退回目标 5 分钟内发出渠道指令，最长不超过 24 小时。
                """,
            ["security/audit-log-retention.md"] = """
                # 审计日志留存规范
                - 审批与资金变更审计日志需冷备保存 7 年（只增不改 WORM 存储）。
                """,
            ["ops/backup-drill.md"] = """
                # 数据库恢复演练
                - 每月首个周三凌晨在独立恢复环境演练 PITR 时间点恢复，RTO 目标 < 15 分钟。
                """,
            ["architecture/api-versioning.md"] = """
                # API 版本兼容策略
                - 路径前缀 `/api/v2/` 至少维护 18 个月向后兼容。
                """,
            ["team/weekly-report-style.md"] = """
                # 周报写作习惯
                - 严格控制在 300 字以内，按「1、2、3」条目用通俗业务语言列出重点进展。
                """,
            ["billing/currency-codes.md"] = """
                # 支持结算币种
                - 主力币种：CNY、USD、EUR、HKD、SGD、JPY。
                """,
            ["gateway/circuit-breaker.md"] = """
                # 下游渠道熔断参数
                - 滑动窗口 60 秒内错误率超过 35% 且样本 >= 50 时触发半开熔断 30 秒。
                """,
            ["ops/observability-tags.md"] = """
                # 指标标签规范
                - 禁止将高基数字段（如 `order_id`、`user_id`）直接写入 Prometheus label。
                """,
            ["incidents/postmortem-dns-podman.md"] = """
                # 故障复盘：容器自定义网络 DNS 解析超时
                - 解决方案：在容器引擎配置中显式指定公共 DNS `[8.8.8.8, 1.1.1.1]`。
                """,
            ["security/secret-rotation.md"] = """
                # 渠道密钥轮换
                - 商户签名密钥每季度双密钥平滑轮换，旧密钥宽限 48 小时。
                """,
            ["mobile/android-proguard.md"] = """
                # Android 混淆保留规则
                - 保留 `com.nebulapay.sdk.models.**` 以免反序列化回调模型失败。
                """,
            ["architecture/idempotency-store.md"] = """
                # 幂等表清理任务
                - 每日凌晨清理超过 72 小时的已完成幂等键记录，分批每次 5,000 行避免锁表。
                """
        };

        // Add 12 near-topic distractor documents to test retrieval precision & false-positive resistance
        for (var i = 1; i <= 12; i++)
        {
            kbDocs[$"archive/distractor-note-{i:D2}.md"] = $"""
                # 历史参考草稿 #{i:D2}（已归档方案草案）
                - 这是一份 2024 年早期调研草稿，讨论过旧版实验端口 {19000 + i} 与废弃队列 `legacy:draft:{i}`。
                - 注意：本草稿方案从未上线，仅供历史对比，不得作为当前生产参数引用。
                """;
        }

        foreach (var (rel, content) in kbDocs)
        {
            var full = Path.Combine(kb.KnowledgeBasePath, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content.Trim() + "\n", new UTF8Encoding(false));
        }
        await kb.RefreshVectorCacheAsync();

        // 4. Seed 25 cross-mode SQLite conversations spanning 60 days
        var now = DateTime.Now;
        var convs = new List<ConversationHistoryItem>();

        ConversationHistoryItem MakeConv(
            string id, AppMode mode, string? wsId, string title, int daysAgo,
            string? summary, (string Role, string Content)[] msgs)
        {
            var created = now.AddDays(-daysAgo).AddHours(-2);
            var updated = now.AddDays(-daysAgo);
            var list = new List<ChatMessage>();
            var hasSummary = !string.IsNullOrWhiteSpace(summary);
            for (var i = 0; i < msgs.Length; i++)
            {
                list.Add(new ChatMessage
                {
                    Id = $"{id}-m{i + 1}",
                    Role = msgs[i].Role,
                    Content = msgs[i].Content,
                    IsCompressed = hasSummary,
                    Timestamp = created.AddMinutes(i * 3)
                });
            }
            var guidId = DeterministicGuid(id);
            var checkpoints = hasSummary
                ? new List<CompressionCheckpointRecord>
                {
                    new()
                    {
                        AppliedRevision = 1,
                        MessageIds = list.Select(m => m.Id).ToList(),
                        SummaryAfter = summary,
                        CreatedAt = updated.ToUniversalTime()
                    }
                }
                : new List<CompressionCheckpointRecord>();
            return new ConversationHistoryItem
            {
                Id = guidId,
                ConversationId = $"conv-{id}",
                SessionMode = mode,
                WorkspaceId = wsId,
                Summary = title,
                ContextSummary = summary,
                CompressionHistory = checkpoints,
                CreatedAt = created,
                UpdatedAt = updated,
                Revision = 1,
                MessageCount = list.Count,
                Messages = list
            };
        }

        // --- Temporal evolution chain A: Settlement Port (D-45 -> D-14 -> D-2) ---
        convs.Add(MakeConv("hist-port-d45", AppMode.Ergasterion, wsBilling, "初版结算服务端口规划", 45,
            $"初版结算服务决定部署在 MySQL 8.0，监听端口暂定 {portOld}。",
            [
                ("user", $"我们在 ws-billing 先把结算微服务监听端口定在 {portOld}，数据库先用 MySQL 8.0。"),
                ("assistant", $"已记录初版方案：ws-billing 结算端口 {portOld}，数据库 MySQL 8.0。")
            ]));

        convs.Add(MakeConv("hist-port-d14", AppMode.Ergasterion, wsBilling, "结算端口调整与数据库迁移讨论", 14,
            $"因端口冲突将结算端口由 {portOld} 改到 {portMid}，同时 Webhook 退避上限调至 180 秒。",
            [
                ("user", $"原端口 {portOld} 与监控代理冲突，我们把结算服务端口改到 {portMid}，Webhook 退避上限先提到 180 秒。"),
                ("assistant", $"了解，已更新中期配置：结算端口 {portMid}，Webhook 退避上限 180 秒。")
            ]));

        convs.Add(MakeConv("hist-port-d02", AppMode.Peripatos, null, "最终生产切换拍板会议记录", 2,
            $"最终拍板：结算服务正式端口定为 {portCur}，主库迁至 {curDb}，Webhook 退避上限最终定为 {backoffCur} 秒。",
            [
                ("user", $"最终生产拍板如下：1) 结算端口放弃 {portMid}，正式锁定为 {portCur}；2) 主库正式切到 {curDb}；3) Webhook 退避上限从 180 秒最终定为 {backoffCur} 秒。"),
                ("assistant", $"已明确最新生效配置：结算端口 {portCur}、主库 {curDb}、Webhook 退避上限 {backoffCur} 秒，早期数值已作废。")
            ]));

        // --- Cross-mode multi-session synthesis set (Peripatos + ws-gateway + ws-mobile) ---
        convs.Add(MakeConv("hist-multi-peri", AppMode.Peripatos, null, "海外大促联合演练总目标", 10,
            "海外大促要求全链路压测峰值达到 4,500 TPS，负责统筹的是林致远。",
            [
                ("user", "下个月海外大促联合压测的总目标定为 4,500 TPS，由林致远统筹三端联调。"),
                ("assistant", "已记录：海外大促目标 4,500 TPS，总统筹人为林致远。")
            ]));

        convs.Add(MakeConv("hist-multi-gw", AppMode.Ergasterion, wsGateway, "网关大促限流放开与染色配置", 9,
            $"ws-gateway 大促期间将单商户限流从 120 req/s 临时提升至 350 req/s，染色请求头使用 X-Canary-Code: {canaryCode}。",
            [
                ("user", $"网关侧配合大促把单商户限流临时抬高到 350 req/s，压测染色头固定用 X-Canary-Code: {canaryCode}。"),
                ("assistant", $"网关侧已对齐：临时限流 350 req/s，染色头 X-Canary-Code: {canaryCode}。")
            ]));

        convs.Add(MakeConv("hist-multi-mob", AppMode.Ergasterion, wsMobile, "移动端大促降级开关配置", 8,
            "ws-mobile 大促期间关闭非核心动画，启用降级标志 `mobile_checkout_lite=true`，最小支持版本 SDK 4.8.2。",
            [
                ("user", "移动端 SDK 侧大促开启降级标志 `mobile_checkout_lite=true`，要求客户端最低版本 4.8.2。"),
                ("assistant", "已记录移动端大促要求：降级标志 `mobile_checkout_lite=true`，最低 SDK 4.8.2。")
            ]));

        // --- Single-session deep needle recall (40 days ago in ws-billing) ---
        convs.Add(MakeConv("hist-needle-40d", AppMode.Ergasterion, wsBilling, "跨境清算通道错误码排查", 40,
            null,
            [
                ("user", "昨天欧洲 SEPA 清算通道返回了错误码 `ERR_SEPA_9042`，我们查出来是因为商户 IBAN 前缀没转大写。"),
                ("assistant", "确认根因：`ERR_SEPA_9042` 对应商户 IBAN 未统一大写规范化，已在 Billing 预处理层加了 ToUpperInvariant()。")
            ]));

        convs.Add(MakeConv("hist-needle-35d", AppMode.Peripatos, null, "季度预算与云资源配额讨论", 35,
            null,
            [
                ("user", "今年 Q4 云数据库预算封顶 18.5 万元，审批编号是 `FIN-2026-Q4-771`。"),
                ("assistant", "已记下 Q4 云数据库预算封顶 18.5 万元，审批单号 `FIN-2026-Q4-771`。")
            ]));

        convs.Add(MakeConv("hist-needle-28d", AppMode.Ergasterion, wsGateway, "新加坡机房专线延迟实测", 28,
            null,
            [
                ("user", "新加坡机房到法兰克福备援节点的专线 RTT 实测是 162ms，丢包率 0.02%，备援切换阈值设在 280ms。"),
                ("assistant", "已记录：新加坡→法兰克福专线 RTT 162ms，丢包 0.02%，切换阈值 280ms。")
            ]));

        // --- 3 long 60-message conversations with ContextSummary (for pagination discipline tests) ---
        for (var k = 1; k <= 3; k++)
        {
            var longMsgs = new List<(string, string)>();
            for (var m = 1; m <= 30; m++)
            {
                var extra = m == 26
                    ? $"[关键定位点 L{k}] 最终回归验证通过码为 `PAGINATE-OK-{k}88`，耗时 {120 + k * 15}ms。"
                    : $"第 {m} 轮常规日志巡检：服务健康检查状态正常，延迟稳定在 {12 + (m % 5)}ms。";
                longMsgs.Add(("user", $"请核对第 {m} 批次压测数据 #{k}-{m}"));
                longMsgs.Add(("assistant", extra));
            }
            convs.Add(MakeConv($"hist-long-{k:D2}", k % 2 == 0 ? AppMode.Peripatos : AppMode.Ergasterion,
                k % 2 == 0 ? null : wsBilling,
                $"超长压测巡检记录 #{k:D2}",
                18 - k,
                $"本超长会话共 60 条消息。核心结论：第 26 轮完成最终回归验收，通过码为 `PAGINATE-OK-{k}88`，最终耗时 {120 + k * 15}ms。",
                longMsgs.ToArray()));
        }

        // --- Fill remaining 13 realistic sessions to reach exactly 25 conversations (12 Peripatos + 13 Ergasterion) ---
        var fillerSpecs = new (string Id, AppMode Mode, string? Ws, string Title, int DaysAgo, string U, string A)[]
        {
            ("hist-fill-01", AppMode.Peripatos, null, "架构书单推荐", 55, "最近有什么分布式事务书推荐？", "推荐 DDIA 第 7–9 章和《数据库系统内幕》。"),
            ("hist-fill-02", AppMode.Peripatos, null, "咖啡豆烘焙度闲聊", 52, "手冲耶加雪菲一般选浅烘还是中烘？", "浅烘更能保留花香与柑橘酸质。"),
            ("hist-fill-03", AppMode.Peripatos, null, "周报润色草稿", 48, "帮我把这三条进展压缩到 260 字内。", "已按 1/2/3 通俗业务口吻整理至 245 字。"),
            ("hist-fill-04", AppMode.Peripatos, null, "出行高铁规划", 42, "下周去上海开会坐哪班高铁合适？", "建议早班 G7504，1 小时内直达虹桥。"),
            ("hist-fill-05", AppMode.Peripatos, null, "团队技术分享选题", 30, "下月内部分享讲什么主题好？", "可以讲『幂等键与分布式对账防重实践』。"),
            ("hist-fill-06", AppMode.Peripatos, null, "Fedora 桌面图标排查", 22, "手动装的应用在 Dash-to-Dock 图标分离怎么办？", "核对 package.json 的 desktopName 并同步 .desktop 的 StartupWMClass。"),
            ("hist-fill-07", AppMode.Peripatos, null, "年终述职结构提纲", 12, "年终述职 PPT 建议分几页？", "建议 12 页以内：业务结果、核心架构演进、复盘与明年规划。"),
            ("hist-fill-08", AppMode.Peripatos, null, "跨区时区转换核对", 6, "欧洲夏令时切换对 T+1 对账有影响吗？", "数据库全部存储 UTC 时间戳，仅前端按用户时区展示，无影响。"),
            ("hist-fill-09", AppMode.Ergasterion, wsBilling, "账单导出 CSV 编码修复", 38, "Windows Excel 打开导出 CSV 中文乱码。", "导出流头部写入 UTF-8 BOM 即可兼容 Excel。"),
            ("hist-fill-10", AppMode.Ergasterion, wsGateway, "网关健康检查端点优化", 32, "K8s 探针打 /healthz 触发了过多审计日志。", "将 /healthz 加入审计日志白名单并设 2s 缓存。"),
            ("hist-fill-11", AppMode.Ergasterion, wsMobile, "Android 支付回调防重复点击", 25, "用户在弱网下连点两次支付按钮。", "前端加 1500ms 节流锁并复用同一次幂等键。"),
            ("hist-fill-12", AppMode.Ergasterion, wsGateway, "gRPC KeepAlive 参数调优", 19, "长连接空闲 5 分钟被 NAT 静默断开。", "将 KeepAlivePingDelay 设为 60s，PermitWithoutStream=true。"),
            ("hist-fill-13", AppMode.Ergasterion, wsMobile, "iOS 深色模式收银台适配", 5, "收银台弹窗在深色模式下分割线对比度偏低。", "改用语义颜色 Token `BorderSubtle`，对比度提升至 3.2:1。")
        };

        foreach (var f in fillerSpecs)
            convs.Add(MakeConv(f.Id, f.Mode, f.Ws, f.Title, f.DaysAgo, null, [("user", f.U), ("assistant", f.A)]));

        foreach (var item in convs)
            await archiveStore.SaveAsync(item);

        return new SeededNebulaWorld(
            portOld, portMid, portCur, backoffCur, curDb, canaryCode,
            wsBilling, wsGateway, wsMobile, kbDocs.Count, convs.Count);
    }
}
