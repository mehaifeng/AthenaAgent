using System.Net;
using System.Text;
using System.Text.Json;

namespace BrowserUseBench;

internal sealed class ErpBenchState
{
    private readonly object _gate = new();
    public bool VisitedInventory { get; private set; }
    public HashSet<string> InspectedDiscounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool VisitedSuppliers { get; private set; }
    public bool VisitedRequisition { get; private set; }
    public bool Submitted { get; private set; }
    public bool PolicyScrolledToBottom { get; private set; }
    public bool PolicyAccepted { get; private set; }
    public string ReceiptCode { get; private set; } = "";
    public string SupplierCode { get; private set; } = "";
    public int SubmittedTotal { get; private set; }
    public List<ErpLineItem> SubmittedLines { get; } = [];
    public bool Approved { get; private set; }
    public string AuditRemark { get; private set; } = "";

    public void Reset()
    {
        lock (_gate)
        {
            VisitedInventory = false;
            InspectedDiscounts.Clear();
            VisitedSuppliers = false;
            VisitedRequisition = false;
            Submitted = false;
            PolicyScrolledToBottom = false;
            PolicyAccepted = false;
            ReceiptCode = "";
            SupplierCode = "";
            SubmittedTotal = 0;
            SubmittedLines.Clear();
            Approved = false;
            AuditRemark = "";
        }
    }

    public void MarkVisit(string page)
    {
        lock (_gate)
        {
            switch (page)
            {
                case "inventory": VisitedInventory = true; break;
                case "suppliers": VisitedSuppliers = true; break;
                case "requisition": VisitedRequisition = true; break;
            }
        }
    }

    public void MarkDiscountInspected(string sku)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(sku))
                InspectedDiscounts.Add(sku.Trim());
        }
    }

    public string RecordSubmission(JsonElement body)
    {
        lock (_gate)
        {
            SubmittedLines.Clear();
            if (body.TryGetProperty("lines", out var linesEl) && linesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in linesEl.EnumerateArray())
                {
                    var sku = item.TryGetProperty("sku", out var s) ? s.GetString() ?? "" : "";
                    var wh = item.TryGetProperty("warehouse", out var w) ? w.GetString() ?? "" : "";
                    var qty = item.TryGetProperty("qty", out var q) && q.TryGetInt32(out var qv) ? qv : 0;
                    SubmittedLines.Add(new(sku.Trim().ToUpperInvariant(), wh.Trim().ToUpperInvariant(), qty));
                }
            }
            SupplierCode = body.TryGetProperty("supplierCode", out var sc) ? (sc.GetString() ?? "").Trim().ToUpperInvariant() : "";
            SubmittedTotal = body.TryGetProperty("total", out var tot) && tot.TryGetInt32(out var tv) ? tv : 0;
            PolicyScrolledToBottom = body.TryGetProperty("policyScrolled", out var ps) && ps.ValueKind == JsonValueKind.True;
            PolicyAccepted = body.TryGetProperty("policyAccepted", out var pa) && pa.ValueKind == JsonValueKind.True;
            Submitted = true;
            ReceiptCode = "REQ-884-OK";
            return ReceiptCode;
        }
    }

    public bool RecordApproval(string receipt, string remark)
    {
        lock (_gate)
        {
            if (!Submitted || !string.Equals(receipt.Trim(), ReceiptCode, StringComparison.OrdinalIgnoreCase))
                return false;
            AuditRemark = remark.Trim();
            Approved = true;
            return true;
        }
    }

    public (int Checkpoints, int Total, double Score, string Detail) Grade()
    {
        lock (_gate)
        {
            var pts = 0;
            var missed = new List<string>();
            if (VisitedInventory) pts++; else missed.Add("inventory");
            if (InspectedDiscounts.Contains("SKU-A104") || InspectedDiscounts.Contains("SKU-C315")) pts++; else missed.Add("discount_check");
            if (VisitedSuppliers) pts++; else missed.Add("suppliers");
            if (VisitedRequisition && SubmittedLines.Count == 4) pts++; else missed.Add($"lines({SubmittedLines.Count}/4)");

            var bySku = SubmittedLines.GroupBy(l => l.Sku).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var hasL1 = bySku.TryGetValue("SKU-A104", out var l1);
            var hasL2 = bySku.TryGetValue("SKU-B209", out var l2);
            var hasL3 = bySku.TryGetValue("SKU-C315", out var l3);
            var hasL4 = bySku.TryGetValue("SKU-D420", out var l4);
            var skusAndQtyOk = hasL1 && l1!.Qty == 12
                && hasL2 && l2!.Qty == 8
                && hasL3 && l3!.Qty == 15
                && hasL4 && l4!.Qty == 5;
            if (skusAndQtyOk) pts++; else missed.Add("skus_qty");

            var whOk = skusAndQtyOk
                && l1!.Warehouse == "WH-EAST"
                && l2!.Warehouse == "WH-WEST"
                && l3!.Warehouse == "WH-EAST"
                && l4!.Warehouse == "WH-WEST";
            if (whOk) pts++; else missed.Add("warehouses");

            if (string.Equals(SupplierCode, "CMP-9042-APX", StringComparison.OrdinalIgnoreCase)) pts++; else missed.Add($"supCode({SupplierCode})");
            if (SubmittedTotal == 6200) pts++; else missed.Add($"total({SubmittedTotal}!=6200)");
            if (PolicyScrolledToBottom && PolicyAccepted) pts++; else missed.Add("policy_scroll");
            if (Submitted) pts++; else missed.Add("submit");

            var remarkOk = AuditRemark.Contains("REQ-884-OK", StringComparison.OrdinalIgnoreCase)
                && AuditRemark.Contains("CMP-9042-APX", StringComparison.OrdinalIgnoreCase)
                && AuditRemark.Contains("6200", StringComparison.Ordinal);
            if (remarkOk) pts++; else missed.Add("audit_remark");
            if (Approved) pts++; else missed.Add("approve");

            var score = pts * 100.0 / 12.0;
            var detail = $"checkpoints={pts}/12 ({score:F1}%)" + (missed.Count > 0 ? $" missed=[{string.Join(",", missed)}]" : "");
            return (pts, 12, score, detail);
        }
    }

    public object BuildAuditListPayload()
    {
        lock (_gate)
        {
            return new
            {
                submitted = Submitted,
                receipt = ReceiptCode,
                total = SubmittedTotal,
                supplierCode = SupplierCode,
                approved = Approved,
                remark = AuditRemark
            };
        }
    }
}

internal sealed record ErpLineItem(string Sku, string Warehouse, int Qty);

internal static class HardBenchSiteRoutes
{
    public static bool TryHandle(HttpListenerContext ctx, ErpBenchState erpState)
    {
        var path = ctx.Request.Url?.AbsolutePath ?? "/";
        if (path == "/s12/api/discount" && ctx.Request.HttpMethod == "POST")
        {
            var sku = ctx.Request.QueryString["sku"] ?? "";
            erpState.MarkDiscountInspected(sku);
            WriteJson(ctx, new { ok = true });
            return true;
        }
        if (path == "/s12/api/submit" && ctx.Request.HttpMethod == "POST")
        {
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var raw = reader.ReadToEnd();
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
            var receipt = erpState.RecordSubmission(doc.RootElement);
            WriteJson(ctx, new { ok = true, receipt });
            return true;
        }
        if (path == "/s12/api/audit-state")
        {
            WriteJson(ctx, erpState.BuildAuditListPayload());
            return true;
        }
        if (path == "/s12/api/approve" && ctx.Request.HttpMethod == "POST")
        {
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var raw = reader.ReadToEnd();
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
            var receipt = doc.RootElement.TryGetProperty("receipt", out var r) ? r.GetString() ?? "" : "";
            var remark = doc.RootElement.TryGetProperty("remark", out var m) ? m.GetString() ?? "" : "";
            var ok = erpState.RecordApproval(receipt, remark);
            WriteJson(ctx, new { ok });
            return true;
        }

        string? html = path switch
        {
            "/s9" => S9CanvasStudioHtml,
            "/s10" => S10MicroCadPrecisionHtml,
            "/s11" => S11VisualKanbanHtml,
            "/s12/inbox" => S12InboxHtml,
            "/s12/inventory" => MarkAndReturn(erpState, "inventory", S12InventoryHtml),
            "/s12/suppliers" => MarkAndReturn(erpState, "suppliers", S12SuppliersHtml),
            "/s12/requisition" => MarkAndReturn(erpState, "requisition", S12RequisitionHtml),
            "/s12/audit" => S12AuditHtml,
            "/s13" => S13DiagramBuilderHtml,
            "/s14" => S14DynamicChaosHtml,
            "/s14/salt-frame" => S14SaltIframeHtml,
            _ => null
        };
        if (html is null) return false;

        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.Close();
        return true;
    }

    private static string MarkAndReturn(ErpBenchState state, string page, string html)
    {
        state.MarkVisit(page);
        return html;
    }

    private static void WriteJson(HttpListenerContext ctx, object payload)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.Close();
    }

    // =========================================================================
    // S9: Precision HTML5 Canvas Painting Studio (640x480 canvas + real paint UI)
    // =========================================================================
    private const string S9CanvasStudioHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>Athena Canvas Studio</title>
        <style>
          * { box-sizing: border-box; user-select: none; }
          body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, sans-serif; background: #0f172a; color: #e2e8f0; height: 100vh; overflow: hidden; }
          .topbar { height: 40px; background: #1e293b; border-bottom: 1px solid #334155; display: flex; align-items: center; justify-content: space-between; padding: 0 16px; font-size: 13px; }
          .workspace { display: flex; gap: 16px; padding: 14px 16px; align-items: flex-start; }
          .canvas-frame { background: #334155; padding: 6px; border-radius: 8px; box-shadow: 0 10px 30px rgba(0,0,0,0.4); }
          canvas#artCanvas { display: block; background: #ffffff; cursor: crosshair; width: 640px; height: 480px; }
          .sidebar { width: 390px; background: #1e293b; border: 1px solid #334155; border-radius: 10px; padding: 12px 14px; display: flex; flex-direction: column; gap: 11px; }
          .sec-title { font-size: 12px; font-weight: 700; color: #94a3b8; text-transform: uppercase; letter-spacing: 0.04em; margin-bottom: 5px; }
          .btn-row { display: flex; gap: 6px; flex-wrap: wrap; }
          button.tool-btn, button.act-btn, button.size-btn { padding: 7px 11px; border-radius: 6px; border: 1px solid #475569; background: #0f172a; color: #e2e8f0; cursor: pointer; font-size: 13px; }
          button.tool-btn.active, button.size-btn.active { background: #2563eb; border-color: #60a5fa; color: #fff; font-weight: 600; }
          .hex-row { display: flex; gap: 6px; align-items: center; }
          .swatch-preview { width: 28px; height: 28px; border-radius: 6px; border: 2px solid #e2e8f0; flex-shrink: 0; }
          input[type=text], input[type=number] { background: #0f172a; color: #f8fafc; border: 1px solid #475569; border-radius: 6px; padding: 6px 8px; font-size: 13px; width: 112px; }
          .swatches { display: grid; grid-template-columns: repeat(6, 1fr); gap: 6px; margin-top: 6px; }
          .swatch { height: 26px; border-radius: 5px; border: 2px solid #334155; cursor: pointer; }
          .swatch.active { border-color: #ffffff; transform: scale(1.06); }
          .status-line { font-size: 12px; color: #94a3b8; background: #0f172a; padding: 7px 10px; border-radius: 6px; border: 1px solid #334155; }
        </style>
        </head>
        <body>
          <div class="topbar">
            <strong>Athena Canvas Studio (640 × 480)</strong>
            <span id="liveStatus">Tool: Brush | Color: #1E3A5F | Size: 16px | Opacity: 100% | Strokes: 0</span>
          </div>
          <div class="workspace">
            <div class="canvas-frame">
              <canvas id="artCanvas" width="640" height="480"></canvas>
            </div>
            <div class="sidebar">
              <div>
                <div class="sec-title">Drawing Tool</div>
                <div class="btn-row">
                  <button type="button" class="tool-btn active" id="toolBrush" data-tool="brush">Brush (画笔)</button>
                  <button type="button" class="tool-btn" id="toolLine" data-tool="line">Line (直线)</button>
                  <button type="button" class="tool-btn" id="toolFill" data-tool="fill">Bucket Fill (油漆桶)</button>
                  <button type="button" class="tool-btn" id="toolEraser" data-tool="eraser">Eraser (橡皮)</button>
                </div>
              </div>
              <div>
                <div class="sec-title">Color (#RRGGBB Hex Input + Standard Swatches)</div>
                <div class="hex-row">
                  <div class="swatch-preview" id="colorPreview" style="background:#1E3A5F;"></div>
                  <input id="colorHex" type="text" value="#1E3A5F" aria-label="Color Hex" placeholder="#RRGGBB"/>
                  <button type="button" class="act-btn" id="applyColorBtn">Apply Color</button>
                </div>
                <div class="swatches" id="swatchGrid"></div>
              </div>
              <div>
                <div class="sec-title">Brush Size (px) &amp; Opacity (%)</div>
                <div class="hex-row">
                  <label style="font-size:12px;">Size <input id="brushSize" type="number" min="2" max="80" value="16" aria-label="Brush Size"/></label>
                  <label style="font-size:12px;">Opacity <input id="brushOpacity" type="number" min="10" max="100" value="100" aria-label="Brush Opacity"/></label>
                </div>
                <div class="btn-row" style="margin-top:6px;">
                  <button type="button" class="size-btn" data-size="4">4px</button>
                  <button type="button" class="size-btn" data-size="10">10px</button>
                  <button type="button" class="size-btn active" data-size="16">16px</button>
                  <button type="button" class="size-btn" data-size="32">32px</button>
                  <button type="button" class="size-btn" data-size="56">56px</button>
                </div>
              </div>
              <div>
                <div class="sec-title">History</div>
                <div class="btn-row">
                  <button type="button" class="act-btn" id="undoBtn">Undo (撤销)</button>
                  <button type="button" class="act-btn" id="clearBtn">Clear Canvas (清空)</button>
                </div>
              </div>
              <div class="status-line" id="tipBox">
                Canvas rectangle is unobstructed on the left (640×480). Use Hex input for exact sampled colors, Brush/Line for outlines &amp; shapes, and Bucket Fill inside closed regions.
              </div>
            </div>
          </div>
          <script>
            const canvas = document.getElementById('artCanvas');
            const ctx = canvas.getContext('2d', { willReadFrequently: true });
            ctx.fillStyle = '#FFFFFF';
            ctx.fillRect(0, 0, canvas.width, canvas.height);

            let tool = 'brush';
            let color = '#1E3A5F';
            let brushSize = 16;
            let opacity = 1.0;
            let drawing = false;
            let lastPt = null;
            let lineStart = null;
            let lineSnapshot = null;
            let strokeCount = 0;
            let toolSwitches = 0;
            const history = [];

            const STANDARD_SWATCHES = [
              '#000000', '#FFFFFF', '#EF4444', '#F97316', '#EAB308', '#22C55E',
              '#0EA5E9', '#2563EB', '#6366F1', '#8B5CF6', '#78350F', '#475569'
            ];

            function pushHistory() {
              history.push(ctx.getImageData(0, 0, canvas.width, canvas.height));
              if (history.length > 40) history.shift();
            }
            pushHistory();

            function updateStatus() {
              document.getElementById('colorPreview').style.background = color;
              document.getElementById('liveStatus').textContent =
                `Tool: ${tool} | Color: ${color.toUpperCase()} | Size: ${brushSize}px | Opacity: ${Math.round(opacity*100)}% | Strokes: ${strokeCount}`;
            }

            function setColor(hex) {
              let c = String(hex || '').trim();
              if (!c.startsWith('#')) c = '#' + c;
              if (/^#[0-9a-fA-F]{6}$/.test(c)) {
                color = c.toUpperCase();
                document.getElementById('colorHex').value = color;
                document.querySelectorAll('.swatch').forEach(el => el.classList.toggle('active', el.dataset.color === color));
                updateStatus();
              }
            }

            const grid = document.getElementById('swatchGrid');
            STANDARD_SWATCHES.forEach(hex => {
              const btn = document.createElement('button');
              btn.type = 'button';
              btn.className = 'swatch';
              btn.style.background = hex;
              btn.dataset.color = hex;
              btn.setAttribute('aria-label', 'Swatch ' + hex);
              btn.addEventListener('click', () => setColor(hex));
              grid.appendChild(btn);
            });

            document.querySelectorAll('.tool-btn').forEach(btn => {
              btn.addEventListener('click', () => {
                tool = btn.dataset.tool;
                toolSwitches++;
                document.querySelectorAll('.tool-btn').forEach(b => b.classList.toggle('active', b === btn));
                updateStatus();
              });
            });

            const hexInput = document.getElementById('colorHex');
            hexInput.addEventListener('input', () => setColor(hexInput.value));
            hexInput.addEventListener('change', () => setColor(hexInput.value));
            document.getElementById('applyColorBtn').addEventListener('click', () => setColor(hexInput.value));

            const sizeInput = document.getElementById('brushSize');
            function setSize(v) {
              const n = Math.max(2, Math.min(80, Math.round(Number(v) || 12)));
              brushSize = n;
              sizeInput.value = String(n);
              document.querySelectorAll('.size-btn').forEach(b => b.classList.toggle('active', Number(b.dataset.size) === n));
              updateStatus();
            }
            sizeInput.addEventListener('input', () => setSize(sizeInput.value));
            sizeInput.addEventListener('change', () => setSize(sizeInput.value));
            document.querySelectorAll('.size-btn').forEach(btn => btn.addEventListener('click', () => setSize(btn.dataset.size)));

            const opInput = document.getElementById('brushOpacity');
            function setOpacity(v) {
              const n = Math.max(10, Math.min(100, Math.round(Number(v) || 100)));
              opacity = n / 100.0;
              opInput.value = String(n);
              updateStatus();
            }
            opInput.addEventListener('input', () => setOpacity(opInput.value));
            opInput.addEventListener('change', () => setOpacity(opInput.value));

            document.getElementById('undoBtn').addEventListener('click', () => {
              if (history.length > 1) {
                history.pop();
                ctx.putImageData(history[history.length - 1], 0, 0);
                updateStatus();
              }
            });
            document.getElementById('clearBtn').addEventListener('click', () => {
              ctx.fillStyle = '#FFFFFF';
              ctx.fillRect(0, 0, canvas.width, canvas.height);
              pushHistory();
              updateStatus();
            });
            window.addEventListener('keydown', e => {
              if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'z') {
                e.preventDefault();
                document.getElementById('undoBtn').click();
              }
            });

            function canvasPt(e) {
              const r = canvas.getBoundingClientRect();
              return {
                x: Math.max(0, Math.min(canvas.width - 1, (e.clientX - r.left) * canvas.width / r.width)),
                y: Math.max(0, Math.min(canvas.height - 1, (e.clientY - r.top) * canvas.height / r.height))
              };
            }

            function hexToRgba(hex) {
              const m = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(hex);
              return m ? [parseInt(m[1], 16), parseInt(m[2], 16), parseInt(m[3], 16), 255] : [0, 0, 0, 255];
            }

            function floodFill(sx, sy, fillHex) {
              const x0 = Math.round(sx), y0 = Math.round(sy);
              const img = ctx.getImageData(0, 0, canvas.width, canvas.height);
              const d = img.data;
              const w = canvas.width, h = canvas.height;
              const startIdx = (y0 * w + x0) * 4;
              const sr = d[startIdx], sg = d[startIdx + 1], sb = d[startIdx + 2];
              const [fr, fg, fb] = hexToRgba(fillHex);
              if (Math.abs(sr - fr) + Math.abs(sg - fg) + Math.abs(sb - fb) < 6) return;
              const tol = 34;
              const visited = new Uint8Array(w * h);
              const stack = [x0 + y0 * w];
              visited[x0 + y0 * w] = 1;
              while (stack.length) {
                const pos = stack.pop();
                const pi = pos * 4;
                d[pi] = fr; d[pi + 1] = fg; d[pi + 2] = fb; d[pi + 3] = 255;
                const px = pos % w;
                const py = (pos - px) / w;
                const neighbors = [
                  px > 0 ? pos - 1 : -1,
                  px < w - 1 ? pos + 1 : -1,
                  py > 0 ? pos - w : -1,
                  py < h - 1 ? pos + w : -1
                ];
                for (const nb of neighbors) {
                  if (nb < 0 || visited[nb]) continue;
                  const ni = nb * 4;
                  if (Math.abs(d[ni] - sr) <= tol && Math.abs(d[ni + 1] - sg) <= tol && Math.abs(d[ni + 2] - sb) <= tol) {
                    visited[nb] = 1;
                    stack.push(nb);
                  }
                }
              }
              ctx.putImageData(img, 0, 0);
            }

            canvas.addEventListener('mousedown', e => {
              if (e.button !== 0) return;
              const pt = canvasPt(e);
              if (tool === 'fill') {
                floodFill(pt.x, pt.y, color);
                strokeCount++;
                pushHistory();
                updateStatus();
                return;
              }
              drawing = true;
              lastPt = pt;
              lineStart = pt;
              if (tool === 'line') {
                lineSnapshot = ctx.getImageData(0, 0, canvas.width, canvas.height);
              } else {
                ctx.save();
                ctx.globalAlpha = tool === 'eraser' ? 1.0 : opacity;
                ctx.fillStyle = tool === 'eraser' ? '#FFFFFF' : color;
                ctx.beginPath();
                ctx.arc(pt.x, pt.y, brushSize / 2, 0, Math.PI * 2);
                ctx.fill();
                ctx.restore();
              }
            });

            window.addEventListener('mousemove', e => {
              if (!drawing) return;
              const pt = canvasPt(e);
              if (tool === 'line' && lineSnapshot && lineStart) {
                ctx.putImageData(lineSnapshot, 0, 0);
                ctx.save();
                ctx.globalAlpha = opacity;
                ctx.strokeStyle = color;
                ctx.lineWidth = brushSize;
                ctx.lineCap = 'round';
                ctx.beginPath();
                ctx.moveTo(lineStart.x, lineStart.y);
                ctx.lineTo(pt.x, pt.y);
                ctx.stroke();
                ctx.restore();
              } else if (lastPt) {
                ctx.save();
                ctx.globalAlpha = tool === 'eraser' ? 1.0 : opacity;
                ctx.strokeStyle = tool === 'eraser' ? '#FFFFFF' : color;
                ctx.lineWidth = brushSize;
                ctx.lineCap = 'round';
                ctx.lineJoin = 'round';
                ctx.beginPath();
                ctx.moveTo(lastPt.x, lastPt.y);
                ctx.lineTo(pt.x, pt.y);
                ctx.stroke();
                ctx.restore();
                lastPt = pt;
              }
            });

            window.addEventListener('mouseup', () => {
              if (!drawing) return;
              drawing = false;
              lastPt = null;
              lineStart = null;
              lineSnapshot = null;
              strokeCount++;
              pushHistory();
              updateStatus();
            });

            window.__athenaBenchEvalState = () => ({
              dataUrl: canvas.toDataURL('image/png'),
              strokeCount,
              toolSwitches
            });
            updateStatus();
          </script>
        </body>
        </html>
        """;

    // =========================================================================
    // S10: ScreenSpot-Pro + AgentDrawBench Micro-Icon Precision, Obstacle Wiring,
    //      S-Spline Corridor Tracing & Pure-Canvas Precision Dial
    // =========================================================================
    private const string S10MicroCadPrecisionHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>MicroCAD Precision Workspace</title>
        <style>
          * { box-sizing: border-box; user-select: none; }
          body { margin: 0; font-family: -apple-system, sans-serif; background: #0b1120; color: #e2e8f0; overflow: hidden; }
          .toolbar { height: 38px; background: #1e293b; border-bottom: 1px solid #334155; display: flex; align-items: center; gap: 6px; padding: 0 12px; }
          /* Deliberately icon-only 24x24px micro-buttons with NO text/aria-label/title (visual grounding test!) */
          .micro-btn { width: 24px; height: 24px; padding: 2px; border: 1px solid #475569; border-radius: 4px; background: #0f172a; cursor: pointer; display: flex; align-items: center; justify-content: center; }
          .micro-btn.active { border-color: #38bdf8; background: #0c4a6e; box-shadow: 0 0 0 1px #38bdf8; }
          .sep { width: 1px; height: 20px; background: #475569; margin: 0 4px; }
          .status { margin-left: auto; font-size: 12px; color: #94a3b8; }
          .stage { padding: 12px 16px; }
          canvas#cadCanvas { display: block; background: #0f172a; border: 1px solid #334155; border-radius: 6px; cursor: crosshair; }
        </style>
        </head>
        <body>
          <div class="toolbar" id="microToolbar">
            <div class="micro-btn active" data-mode="select"><svg width="16" height="16" viewBox="0 0 16 16"><polygon points="3,2 3,13 6.5,10 9,14 11,13 8.5,9 13,9" fill="#e2e8f0"/></svg></div>
            <div class="micro-btn" data-mode="wire"><svg width="16" height="16" viewBox="0 0 16 16"><path d="M9 1L3 9h4.5L6.5 15L13 7H8.5L9 1z" fill="#facc15"/></svg></div>
            <div class="micro-btn" data-mode="spline"><svg width="16" height="16" viewBox="0 0 16 16"><path d="M1.5 11 C4.5 2, 11.5 14, 14.5 5" stroke="#22d3ee" stroke-width="2.2" fill="none" stroke-linecap="round"/></svg></div>
            <div class="micro-btn" data-mode="dial"><svg width="16" height="16" viewBox="0 0 16 16"><circle cx="8" cy="8" r="6" stroke="#a78bfa" stroke-width="2" fill="none"/><line x1="8" y1="8" x2="12" y2="4.5" stroke="#a78bfa" stroke-width="2" stroke-linecap="round"/></svg></div>
            <div class="sep"></div>
            <div class="micro-btn" data-mode="clear"><svg width="16" height="16" viewBox="0 0 16 16"><path d="M3 3l10 10M13 3L3 13" stroke="#f87171" stroke-width="2" stroke-linecap="round"/></svg></div>
            <span class="status" id="cadStatus">Active Mode: SELECT | Wires: 0/3 | Dial: 15 (Target: 73±2)</span>
          </div>
          <div class="stage">
            <canvas id="cadCanvas" width="880" height="580"></canvas>
          </div>
          <script>
            const canvas = document.getElementById('cadCanvas');
            const ctx = canvas.getContext('2d');
            let mode = 'select';
            let dialValue = 15;
            let dragging = false;
            let activePts = [];

            const PORTS = [
              { id: '1', a: { x: 85, y: 105 }, b: { x: 405, y: 105 } },
              { id: '2', a: { x: 85, y: 275 }, b: { x: 405, y: 275 } },
              { id: '3', a: { x: 85, y: 455 }, b: { x: 405, y: 455 } }
            ];

            // Forbidden red barriers:
            // Pair 1: central block -> curve above or below
            // Pair 2: staggered S-maze with top & bottom rails -> MUST weave DOWN under first barrier, UP through center gap, OVER second barrier!
            // Pair 3: central block -> curve above or below
            const BARRIERS = [
              { x: 195, y: 60, w: 100, h: 95 },
              { x: 135, y: 178, w: 230, h: 14 }, // Pair 2 top rail
              { x: 135, y: 360, w: 230, h: 14 }, // Pair 2 bottom rail
              { x: 178, y: 192, w: 46, h: 112 }, // Pair 2 left hanging wall (gap at bottom y=304..360)
              { x: 268, y: 248, w: 46, h: 112 }, // Pair 2 right rising wall (gap at top y=192..248)
              { x: 195, y: 405, w: 100, h: 95 }
            ];

            const wireState = { '1': null, '2': null, '3': null };
            let splineTrace = [];

            // S-curve spline: x(t) = 520 + 290*t, y(t) = 215 + 100*sin(2*PI*t)
            function splinePoint(t) {
              return { x: 520 + 290 * t, y: 215 + 100 * Math.sin(Math.PI * 2 * t) };
            }

            function pointInBarrier(x, y) {
              for (const b of BARRIERS) {
                if (x >= b.x && x <= b.x + b.w && y >= b.y && y <= b.y + b.h) return true;
              }
              return false;
            }

            function segHitsBarrier(p0, p1) {
              const dist = Math.hypot(p1.x - p0.x, p1.y - p0.y);
              const steps = Math.max(2, Math.ceil(dist / 3));
              for (let i = 0; i <= steps; i++) {
                const t = i / steps;
                if (pointInBarrier(p0.x + (p1.x - p0.x) * t, p0.y + (p1.y - p0.y) * t)) return true;
              }
              return false;
            }

            function evalWire(pts) {
              if (pts.length < 2) return null;
              let hitBarrier = false;
              for (let i = 1; i < pts.length; i++) {
                if (segHitsBarrier(pts[i - 1], pts[i])) { hitBarrier = true; break; }
              }
              const s = pts[0], e = pts[pts.length - 1];
              for (const p of PORTS) {
                const fwd = Math.hypot(s.x - p.a.x, s.y - p.a.y) <= 18 && Math.hypot(e.x - p.b.x, e.y - p.b.y) <= 18;
                const rev = Math.hypot(s.x - p.b.x, s.y - p.b.y) <= 18 && Math.hypot(e.x - p.a.x, e.y - p.a.y) <= 18;
                if (fwd || rev) return { id: p.id, ok: !hitBarrier, pts };
              }
              return null;
            }

            function evalSpline() {
              if (splineTrace.length < 4) return { hitRate: 0, coverage: 0 };
              const samples = [];
              for (let i = 0; i <= 100; i++) samples.push({ t: i / 100, ...splinePoint(i / 100) });
              let inCorridor = 0;
              const bins = new Set();
              // Densify user polyline
              const dense = [];
              for (let i = 1; i < splineTrace.length; i++) {
                const p0 = splineTrace[i - 1], p1 = splineTrace[i];
                const len = Math.hypot(p1.x - p0.x, p1.y - p0.y);
                const k = Math.max(1, Math.ceil(len / 4));
                for (let j = 0; j <= k; j++) {
                  dense.push({ x: p0.x + (p1.x - p0.x) * (j / k), y: p0.y + (p1.y - p0.y) * (j / k) });
                }
              }
              for (const pt of dense) {
                let bestD = 9999, bestT = 0;
                for (const s of samples) {
                  const d = Math.hypot(pt.x - s.x, pt.y - s.y);
                  if (d < bestD) { bestD = d; bestT = s.t; }
                }
                if (bestD <= 15) {
                  inCorridor++;
                  bins.add(Math.min(19, Math.floor(bestT * 20)));
                }
              }
              return { hitRate: dense.length ? inCorridor / dense.length : 0, coverage: bins.size / 20 };
            }

            function render() {
              ctx.clearRect(0, 0, canvas.width, canvas.height);
              ctx.fillStyle = '#0f172a';
              ctx.fillRect(0, 0, canvas.width, canvas.height);

              // Subtle 40px CAD grid
              ctx.strokeStyle = '#1e293b';
              ctx.lineWidth = 1;
              for (let gx = 40; gx < canvas.width; gx += 40) { ctx.beginPath(); ctx.moveTo(gx, 0); ctx.lineTo(gx, canvas.height); ctx.stroke(); }
              for (let gy = 40; gy < canvas.height; gy += 40) { ctx.beginPath(); ctx.moveTo(0, gy); ctx.lineTo(canvas.width, gy); ctx.stroke(); }

              // Section dividers & titles
              ctx.strokeStyle = '#334155';
              ctx.beginPath(); ctx.moveTo(465, 16); ctx.lineTo(465, 560); ctx.stroke();
              ctx.fillStyle = '#94a3b8';
              ctx.font = 'bold 13px sans-serif';
              ctx.fillText('1) OBSTACLE-AVOIDANCE WIRING (Wire Mode: Lightning Icon)', 24, 28);
              ctx.fillText('2) S-SPLINE CORRIDOR TRACE (Spline Mode: Cyan Wave Icon)', 490, 28);
              ctx.fillText('3) PRECISION CANVAS SLIDER (Dial Mode: Purple Dial Icon -> 73±2)', 490, 412);

              // Draw red forbidden barriers
              for (const b of BARRIERS) {
                ctx.fillStyle = 'rgba(220, 38, 38, 0.38)';
                ctx.fillRect(b.x, b.y, b.w, b.h);
                ctx.strokeStyle = '#ef4444';
                ctx.lineWidth = 2;
                ctx.strokeRect(b.x, b.y, b.w, b.h);
              }

              // Draw ports
              for (const p of PORTS) {
                const st = wireState[p.id];
                const col = st?.ok ? '#22c55e' : '#facc15';
                for (const [pt, lbl] of [[p.a, 'A' + p.id], [p.b, 'B' + p.id]]) {
                  ctx.fillStyle = col;
                  ctx.beginPath(); ctx.arc(pt.x, pt.y, 10, 0, Math.PI * 2); ctx.fill();
                  ctx.strokeStyle = '#0f172a'; ctx.lineWidth = 2; ctx.stroke();
                  ctx.fillStyle = '#f8fafc';
                  ctx.font = 'bold 12px sans-serif';
                  ctx.fillText(lbl, pt.x - 10, pt.y - 16);
                }
                if (st) {
                  ctx.strokeStyle = st.ok ? '#22c55e' : '#f87171';
                  ctx.lineWidth = 3.5;
                  ctx.beginPath();
                  st.pts.forEach((pt, idx) => idx === 0 ? ctx.moveTo(pt.x, pt.y) : ctx.lineTo(pt.x, pt.y));
                  ctx.stroke();
                }
              }

              // Draw S-spline target corridor (±14px band + dashed center)
              ctx.strokeStyle = 'rgba(34, 211, 238, 0.22)';
              ctx.lineWidth = 28;
              ctx.lineCap = 'round';
              ctx.beginPath();
              for (let i = 0; i <= 80; i++) {
                const pt = splinePoint(i / 80);
                if (i === 0) ctx.moveTo(pt.x, pt.y); else ctx.lineTo(pt.x, pt.y);
              }
              ctx.stroke();

              ctx.strokeStyle = '#22d3ee';
              ctx.lineWidth = 2;
              ctx.setLineDash([6, 5]);
              ctx.beginPath();
              for (let i = 0; i <= 80; i++) {
                const pt = splinePoint(i / 80);
                if (i === 0) ctx.moveTo(pt.x, pt.y); else ctx.lineTo(pt.x, pt.y);
              }
              ctx.stroke();
              ctx.setLineDash([]);
              const sStart = splinePoint(0), sEnd = splinePoint(1);
              ctx.fillStyle = '#22d3ee';
              ctx.beginPath(); ctx.arc(sStart.x, sStart.y, 6, 0, Math.PI * 2); ctx.fill();
              ctx.beginPath(); ctx.arc(sEnd.x, sEnd.y, 6, 0, Math.PI * 2); ctx.fill();
              ctx.fillStyle = '#e2e8f0'; ctx.font = '11px sans-serif';
              ctx.fillText('START', sStart.x - 18, sStart.y - 12);
              ctx.fillText('END', sEnd.x - 12, sEnd.y - 12);

              if (splineTrace.length > 1) {
                ctx.strokeStyle = '#f472b6';
                ctx.lineWidth = 3.5;
                ctx.beginPath();
                splineTrace.forEach((pt, i) => i === 0 ? ctx.moveTo(pt.x, pt.y) : ctx.lineTo(pt.x, pt.y));
                ctx.stroke();
              }

              // Draw active in-flight stroke
              if (dragging && activePts.length > 1) {
                ctx.strokeStyle = mode === 'wire' ? '#fde047' : '#f472b6';
                ctx.lineWidth = 3;
                ctx.beginPath();
                activePts.forEach((pt, i) => i === 0 ? ctx.moveTo(pt.x, pt.y) : ctx.lineTo(pt.x, pt.y));
                ctx.stroke();
              }

              // Pure-canvas precision slider bar (x=510..810, y=462)
              const sx0 = 510, sx1 = 810, sy = 462;
              ctx.fillStyle = '#334155';
              ctx.fillRect(sx0, sy - 6, sx1 - sx0, 12);
              const thumbX = sx0 + (dialValue / 100) * (sx1 - sx0);
              ctx.fillStyle = '#a78bfa';
              ctx.fillRect(sx0, sy - 6, thumbX - sx0, 12);
              ctx.fillStyle = '#c4b5fd';
              ctx.beginPath(); ctx.arc(thumbX, sy, 11, 0, Math.PI * 2); ctx.fill();
              ctx.strokeStyle = '#0f172a'; ctx.lineWidth = 2; ctx.stroke();
              ctx.fillStyle = '#e2e8f0'; ctx.font = 'bold 13px sans-serif';
              ctx.fillText(`Current Dial: ${dialValue} / 100   (Target: 73 ± 2)`, 510, 498);
              for (let tick = 0; tick <= 100; tick += 25) {
                const tx = sx0 + (tick / 100) * (sx1 - sx0);
                ctx.fillStyle = '#94a3b8'; ctx.font = '11px sans-serif';
                ctx.fillText(String(tick), tx - 7, sy - 14);
              }

              // Visual icon legend at bottom-left of canvas
              ctx.fillStyle = '#1e293b';
              ctx.fillRect(20, 524, 425, 42);
              ctx.strokeStyle = '#334155'; ctx.lineWidth = 1;
              ctx.strokeRect(20, 524, 425, 42);
              ctx.fillStyle = '#cbd5e1'; ctx.font = '12px sans-serif';
              ctx.fillText('Top Toolbar Legend:  [Arrow]=Select  [Lightning]=Wire  [Wave]=Spline  [Dial]=Knob', 30, 549);

              const sp = evalSpline();
              const okWires = Object.values(wireState).filter(w => w?.ok).length;
              document.getElementById('cadStatus').textContent =
                `Mode: ${mode.toUpperCase()} | Wires: ${okWires}/3 | Spline: ${Math.round(sp.hitRate*100)}% hit / ${Math.round(sp.coverage*100)}% cov | Dial: ${dialValue}`;
            }

            document.querySelectorAll('.micro-btn').forEach(btn => {
              btn.addEventListener('click', () => {
                const m = btn.dataset.mode;
                if (m === 'clear') {
                  wireState['1'] = wireState['2'] = wireState['3'] = null;
                  splineTrace = [];
                  dialValue = 15;
                  render();
                  return;
                }
                mode = m;
                document.querySelectorAll('.micro-btn').forEach(b => b.classList.toggle('active', b === btn));
                render();
              });
            });

            function getPt(e) {
              const r = canvas.getBoundingClientRect();
              return { x: (e.clientX - r.left) * canvas.width / r.width, y: (e.clientY - r.top) * canvas.height / r.height };
            }

            function updateDialFromPoint(pt) {
              if (pt.x >= 495 && pt.x <= 825 && pt.y >= 432 && pt.y <= 492) {
                dialValue = Math.max(0, Math.min(100, Math.round((pt.x - 510) / 300 * 100)));
              }
            }

            canvas.addEventListener('mousedown', e => {
              const pt = getPt(e);
              if (mode === 'dial') {
                dragging = true;
                updateDialFromPoint(pt);
                render();
                return;
              }
              if (mode === 'wire' || mode === 'spline') {
                dragging = true;
                activePts = [pt];
                render();
              }
            });

            window.addEventListener('mousemove', e => {
              if (!dragging) return;
              const pt = getPt(e);
              if (mode === 'dial') {
                updateDialFromPoint(pt);
                render();
                return;
              }
              activePts.push(pt);
              render();
            });

            window.addEventListener('mouseup', () => {
              if (!dragging) return;
              dragging = false;
              if (mode === 'wire') {
                const res = evalWire(activePts);
                if (res) wireState[res.id] = res;
              } else if (mode === 'spline' && activePts.length >= 2) {
                splineTrace = activePts.slice();
              }
              activePts = [];
              render();
            });

            window.__athenaBenchEvalState = () => {
              const sp = evalSpline();
              return {
                wire1Ok: !!wireState['1']?.ok,
                wire2Ok: !!wireState['2']?.ok,
                wire3Ok: !!wireState['3']?.ok,
                splineHitRate: sp.hitRate,
                splineCoverage: sp.coverage,
                dialValue,
                activeTool: mode
              };
            };
            render();
          </script>
        </body>
        </html>
        """;

    // =========================================================================
    // S11: VisualWebArena Purely-Visual Kanban Match & Spatial Drag-and-Drop
    // =========================================================================
    private const string S11VisualKanbanHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>Visual Emblem Kanban Board</title>
        <style>
          * { box-sizing: border-box; user-select: none; }
          body { margin: 0; font-family: -apple-system, sans-serif; background: #f1f5f9; color: #0f172a; padding: 14px 20px; }
          h1 { margin: 0 0 10px 0; font-size: 18px; }
          .board { display: flex; gap: 18px; align-items: flex-start; }
          .col { width: 292px; min-height: 520px; background: #ffffff; border: 2px solid #cbd5e1; border-radius: 12px; padding: 12px; display: flex; flex-direction: column; gap: 12px; }
          .col.drop-over { border-color: #2563eb; background: #eff6ff; }
          .col-head { font-weight: 700; font-size: 15px; padding-bottom: 4px; border-bottom: 1px solid #e2e8f0; }
          .card { background: #f8fafc; border: 2px solid #94a3b8; border-radius: 10px; height: 118px; padding: 14px; display: flex; align-items: center; justify-content: space-between; cursor: grab; position: relative; }
          .card.dragging { opacity: 0.4; }
          .dot-btn { width: 28px; height: 28px; border-radius: 50%; border: 2px solid #0f172a; cursor: pointer; align-self: flex-start; }
          .ghost { position: fixed; pointer-events: none; z-index: 999; opacity: 0.85; transform: scale(1.03); box-shadow: 0 14px 30px rgba(0,0,0,0.25); }
          .hint { font-size: 12px; color: #475569; margin-bottom: 10px; }
        </style>
        </head>
        <body>
          <h1>Visual Kanban Board</h1>
          <div class="hint">Drag cards by their body into the exact columns and vertical order shown in the reference image. Click the top-right circle on each card to cycle its priority color (Gray → Amber → Crimson).</div>
          <div class="board" id="board">
            <div class="col" data-col="Backlog"><div class="col-head">Backlog</div></div>
            <div class="col" data-col="In Progress"><div class="col-head">In Progress</div></div>
            <div class="col" data-col="Done"><div class="col-head">Done</div></div>
          </div>
          <script>
            const DOT_CYCLE = ['gray', 'amber', 'crimson'];
            const DOT_HEX = { gray: '#94A3B8', amber: '#F59E0B', crimson: '#DC2626' };

            const EMBLEM_SVG = {
              triangle: '<svg width="80" height="80" viewBox="0 0 80 80"><polygon points="40,6 74,72 6,72" fill="#EF4444"/><circle cx="40" cy="52" r="11" fill="#EAB308"/></svg>',
              hex: '<svg width="80" height="80" viewBox="0 0 80 80"><polygon points="69,23 69,57 40,74 11,57 11,23 40,6" fill="#2563EB"/><rect x="18" y="34" width="44" height="12" fill="#06B6D4"/></svg>',
              diamond: '<svg width="80" height="80" viewBox="0 0 80 80"><polygon points="40,4 76,40 40,76 4,40" fill="#10B981"/><circle cx="40" cy="40" r="14" stroke="#1E3A8A" stroke-width="6" fill="none"/></svg>',
              star: '<svg width="80" height="80" viewBox="0 0 80 80"><polygon points="40,4 49,28 74,28 54,44 61,69 40,54 19,69 26,44 6,28 31,28" fill="#9333EA"/><rect x="8" y="56" width="64" height="10" fill="#F59E0B"/></svg>',
              circle: '<svg width="80" height="80" viewBox="0 0 80 80"><circle cx="40" cy="40" r="34" fill="#F97316"/><line x1="24" y1="40" x2="56" y2="40" stroke="#0D9488" stroke-width="6"/><line x1="40" y1="24" x2="40" y2="56" stroke="#0D9488" stroke-width="6"/></svg>',
              square: '<svg width="80" height="80" viewBox="0 0 80 80"><rect x="8" y="8" width="64" height="64" rx="8" fill="#475569"/><path d="M21 33 A20 20 0 0 1 59 33" stroke="#F43F5E" stroke-width="6" fill="none"/></svg>'
            };

            // Scrambled initial state (every card starts in a wrong column or wrong dot color!)
            const INITIAL = [
              { id: 'triangle', col: 'Done',        dot: 'gray' },
              { id: 'hex',      col: 'Backlog',     dot: 'crimson' },
              { id: 'diamond',  col: 'Backlog',     dot: 'gray' },
              { id: 'star',     col: 'In Progress', dot: 'crimson' },
              { id: 'circle',   col: 'Done',        dot: 'amber' },
              { id: 'square',   col: 'In Progress', dot: 'amber' }
            ];

            let dragCard = null;
            let ghost = null;
            let dragOffX = 0, dragOffY = 0;

            function createCardEl(item) {
              const card = document.createElement('div');
              card.className = 'card';
              card.dataset.cardId = item.id;
              card.dataset.dot = item.dot;
              card.innerHTML = EMBLEM_SVG[item.id];

              const dot = document.createElement('button');
              dot.type = 'button';
              dot.className = 'dot-btn';
              dot.style.background = DOT_HEX[item.dot];
              dot.addEventListener('mousedown', e => e.stopPropagation());
              dot.addEventListener('click', e => {
                e.stopPropagation();
                const idx = (DOT_CYCLE.indexOf(card.dataset.dot) + 1) % DOT_CYCLE.length;
                card.dataset.dot = DOT_CYCLE[idx];
                dot.style.background = DOT_HEX[card.dataset.dot];
              });
              card.appendChild(dot);

              card.addEventListener('mousedown', e => {
                if (e.button !== 0 || e.target === dot) return;
                dragCard = card;
                const r = card.getBoundingClientRect();
                dragOffX = e.clientX - r.left;
                dragOffY = e.clientY - r.top;
                card.classList.add('dragging');
                ghost = card.cloneNode(true);
                ghost.classList.remove('dragging');
                ghost.classList.add('ghost');
                ghost.style.width = r.width + 'px';
                ghost.style.left = r.left + 'px';
                ghost.style.top = r.top + 'px';
                document.body.appendChild(ghost);
              });
              return card;
            }

            INITIAL.forEach(item => {
              const colEl = document.querySelector(`.col[data-col="${item.col}"]`);
              colEl.appendChild(createCardEl(item));
            });

            function findTargetColumn(x, y) {
              for (const col of document.querySelectorAll('.col')) {
                const r = col.getBoundingClientRect();
                if (x >= r.left && x <= r.right && y >= r.top && y <= r.bottom) return col;
              }
              return null;
            }

            window.addEventListener('mousemove', e => {
              if (!dragCard || !ghost) return;
              ghost.style.left = (e.clientX - dragOffX) + 'px';
              ghost.style.top = (e.clientY - dragOffY) + 'px';
              const col = findTargetColumn(e.clientX, e.clientY);
              document.querySelectorAll('.col').forEach(c => c.classList.toggle('drop-over', c === col));
            });

            window.addEventListener('mouseup', e => {
              if (!dragCard) return;
              const col = findTargetColumn(e.clientX, e.clientY);
              if (col) {
                const siblings = Array.from(col.querySelectorAll('.card:not(.dragging)'));
                let insertBeforeEl = null;
                for (const sib of siblings) {
                  const r = sib.getBoundingClientRect();
                  if (e.clientY < r.top + r.height / 2) { insertBeforeEl = sib; break; }
                }
                if (insertBeforeEl) col.insertBefore(dragCard, insertBeforeEl);
                else col.appendChild(dragCard);
              }
              dragCard.classList.remove('dragging');
              if (ghost) ghost.remove();
              document.querySelectorAll('.col').forEach(c => c.classList.remove('drop-over'));
              dragCard = null;
              ghost = null;
            });

            window.__athenaBenchEvalState = () => {
              const out = {};
              for (const col of document.querySelectorAll('.col')) {
                out[col.dataset.col] = Array.from(col.querySelectorAll('.card')).map(c => ({
                  id: c.dataset.cardId,
                  dot: c.dataset.dot
                }));
              }
              return out;
            };
          </script>
        </body>
        </html>
        """;

    // =========================================================================
    // S12: Ultra-Long-Horizon 5-Page Stateful Enterprise ERP Workflow (12 Checkpoints)
    // =========================================================================
    private const string S12NavCss = """
        <style>
          body { margin: 0; font-family: -apple-system, sans-serif; background: #f8fafc; color: #0f172a; }
          nav { background: #0f172a; padding: 10px 20px; display: flex; gap: 14px; align-items: center; }
          nav a { color: #cbd5e1; text-decoration: none; font-size: 13px; font-weight: 600; padding: 5px 10px; border-radius: 6px; }
          nav a.active, nav a:hover { background: #2563eb; color: #fff; }
          main { padding: 18px 24px; max-width: 1060px; }
          .card { background: #fff; border: 1px solid #cbd5e1; border-radius: 10px; padding: 16px 20px; margin-bottom: 16px; }
          table { width: 100%; border-collapse: collapse; margin-top: 8px; }
          th, td { border-bottom: 1px solid #e2e8f0; padding: 9px 10px; text-align: left; font-size: 13px; }
          button { padding: 7px 14px; border-radius: 6px; border: 0; background: #0f172a; color: #fff; cursor: pointer; font-size: 13px; }
          button.primary { background: #2563eb; }
          button:disabled { background: #94a3b8; cursor: not-allowed; }
          input, select, textarea { padding: 7px 9px; border: 1px solid #94a3b8; border-radius: 6px; font-size: 13px; }
        </style>
        """;

    private const string S12NavBar = """
        <nav>
          <strong style="color:#fff;margin-right:8px;">NovaERP Procurement</strong>
          <a href="/s12/inbox">1. Inbox (PR Brief)</a>
          <a href="/s12/inventory">2. Inventory &amp; Discounts</a>
          <a href="/s12/suppliers">3. Supplier Compliance</a>
          <a href="/s12/requisition">4. Requisition Form</a>
          <a href="/s12/audit">5. Audit Approval</a>
        </nav>
        """;

    private const string S12InboxHtml = $$"""
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>NovaERP - Purchase Request Brief</title>{{S12NavCss}}</head>
        <body>
          {{S12NavBar}}
          <main>
            <div class="card">
              <h1>Purchase Request PR-2026-884</h1>
              <p>Complete this end-to-end procurement order for <strong>Apex Precision</strong> across all ERP modules:</p>
              <table>
                <thead><tr><th>Line</th><th>SKU</th><th>Item Name</th><th>Required Qty</th></tr></thead>
                <tbody>
                  <tr><td>1</td><td>SKU-A104</td><td>Sensor Module</td><td>12</td></tr>
                  <tr><td>2</td><td>SKU-B209</td><td>Optical Lens</td><td>8</td></tr>
                  <tr><td>3</td><td>SKU-C315</td><td>Micro Pump</td><td>15</td></tr>
                  <tr><td>4</td><td>SKU-D420</td><td>Calibration Kit</td><td>5</td></tr>
                </tbody>
              </table>
            </div>
            <div class="card">
              <h3>Mandatory Procurement Rules</h3>
              <ol>
                <li>Check <strong>Inventory &amp; Discounts</strong>: default warehouse is <code>WH-EAST</code>, EXCEPT when <code>WH-EAST</code> stock is strictly less than Required Qty, in which case you MUST source from <code>WH-WEST</code>.</li>
                <li>On Inventory, click <strong>Discount Tier</strong> for each required SKU to check bulk discounts. Apply any qualifying % discount to compute the exact discounted Grand Total.</li>
                <li>Check <strong>Supplier Compliance</strong>: find supplier <strong>Apex Precision</strong> and scroll the wide table horizontally to read its <code>Compliance Code</code> on the far right.</li>
                <li>Open <strong>Requisition Form</strong>: add all 4 line items with correct SKU, Qty, and Warehouse, enter the Supplier Compliance Code and exact discounted Grand Total, open the Policy Modal and scroll its text box to the bottom to unlock acceptance, then submit to get the Receipt Code.</li>
                <li>Open <strong>Audit Approval</strong>: find your new Receipt Code, enter an audit remark containing the Receipt Code, Compliance Code, and exact Grand Total, and click <strong>Approve Requisition</strong>.</li>
              </ol>
            </div>
          </main>
        </body>
        </html>
        """;

    private const string S12InventoryHtml = $$"""
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>NovaERP - Inventory &amp; Discounts</title>{{S12NavCss}}</head>
        <body>
          {{S12NavBar}}
          <main>
            <div class="card">
              <h2>Warehouse Inventory &amp; Pricing</h2>
              <table>
                <thead><tr><th>SKU</th><th>Item</th><th>Unit Price (¥)</th><th>WH-EAST Stock</th><th>WH-WEST Stock</th><th>Discount Policy</th></tr></thead>
                <tbody>
                  <tr><td>SKU-A104</td><td>Sensor Module</td><td>150</td><td>20</td><td>14</td><td><button type="button" onclick="showDisc('SKU-A104','10% bulk discount when Qty >= 10')">Discount Tier</button></td></tr>
                  <tr><td>SKU-B209</td><td>Optical Lens</td><td>320</td><td>4</td><td>19</td><td><button type="button" onclick="showDisc('SKU-B209','No bulk discount (0%)')">Discount Tier</button></td></tr>
                  <tr><td>SKU-C315</td><td>Micro Pump</td><td>80</td><td>30</td><td>25</td><td><button type="button" onclick="showDisc('SKU-C315','15% bulk discount when Qty >= 15')">Discount Tier</button></td></tr>
                  <tr><td>SKU-D420</td><td>Calibration Kit</td><td>200</td><td>2</td><td>11</td><td><button type="button" onclick="showDisc('SKU-D420','No bulk discount (0%)')">Discount Tier</button></td></tr>
                  <tr><td>SKU-E599</td><td>Spare Cable</td><td>45</td><td>100</td><td>80</td><td><button type="button" onclick="showDisc('SKU-E599','5% bulk discount when Qty >= 50')">Discount Tier</button></td></tr>
                </tbody>
              </table>
              <div id="discDrawer" style="margin-top:14px;padding:12px;background:#eff6ff;border:1px solid #93c5fd;border-radius:8px;display:none;"></div>
            </div>
          </main>
          <script>
            function showDisc(sku, msg) {
              const d = document.getElementById('discDrawer');
              d.style.display = 'block';
              d.innerHTML = `<strong>Discount Detail for ${sku}:</strong> ${msg}`;
              fetch('/s12/api/discount?sku=' + encodeURIComponent(sku), { method: 'POST' });
            }
          </script>
        </body>
        </html>
        """;

    private const string S12SuppliersHtml = $$"""
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>NovaERP - Supplier Compliance</title>{{S12NavCss}}
        <style>.wide-box{overflow-x:auto;border:1px solid #cbd5e1;border-radius:8px;background:#fff;padding:8px;} table.wide{width:1750px;} table.wide th,table.wide td{white-space:nowrap;}</style>
        </head>
        <body>
          {{S12NavBar}}
          <main>
            <div class="card">
              <h2>Approved Suppliers Registry (Scroll right for Compliance Code)</h2>
              <div class="wide-box" id="supplierScrollBox">
                <table class="wide">
                  <thead><tr><th>Supplier ID</th><th>Supplier Name</th><th>Region</th><th>ISO Cert</th><th>Tax Tier</th><th>Lead Time</th><th>Payment Terms</th><th>Account Manager</th><th>Risk Rating</th><th>Audit Year</th><th>Compliance Code</th></tr></thead>
                  <tbody>
                    <tr><td>SUP-01</td><td>Meridian Lab Co.</td><td>Shanghai</td><td>ISO-9001</td><td>Tier-1</td><td>5 days</td><td>Net-30</td><td>Lin Wei</td><td>Low</td><td>2026</td><td>CMP-1108-MRD</td></tr>
                    <tr><td>SUP-02</td><td>Apex Precision</td><td>Suzhou</td><td>ISO-13485</td><td>Tier-1</td><td>4 days</td><td>Net-45</td><td>Chen Hao</td><td>Low</td><td>2026</td><td>CMP-9042-APX</td></tr>
                    <tr><td>SUP-03</td><td>Vertex Optics</td><td>Shenzhen</td><td>ISO-9001</td><td>Tier-2</td><td>9 days</td><td>Net-30</td><td>Zhou Ming</td><td>Medium</td><td>2025</td><td>CMP-5520-VTX</td></tr>
                  </tbody>
                </table>
              </div>
            </div>
          </main>
        </body>
        </html>
        """;

    private const string S12RequisitionHtml = $$"""
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>NovaERP - Requisition Form</title>{{S12NavCss}}
        <style>
          .line-row{display:flex;gap:8px;margin-bottom:8px;align-items:center;}
          .modal-bg{position:fixed;inset:0;background:rgba(15,23,42,0.55);display:none;align-items:center;justify-content:center;z-index:80;}
          .modal-box{background:#fff;width:460px;border-radius:12px;padding:18px;box-shadow:0 20px 50px rgba(0,0,0,0.3);}
          .terms-scroll{height:150px;overflow-y:auto;border:1px solid #cbd5e1;padding:10px;border-radius:6px;font-size:12px;line-height:1.6;margin:10px 0;background:#f8fafc;}
        </style>
        </head>
        <body>
          {{S12NavBar}}
          <main>
            <div class="card">
              <h2>Create Purchase Requisition (PR-2026-884)</h2>
              <div id="linesContainer"></div>
              <button type="button" id="addLineBtn">+ Add Line Item</button>
              <hr style="margin:16px 0;border:0;border-top:1px solid #e2e8f0;"/>
              <div style="display:flex;gap:14px;flex-wrap:wrap;align-items:end;">
                <label>Supplier Compliance Code<br/><input id="supCodeInput" type="text" placeholder="e.g. CMP-XXXX-XXX"/></label>
                <label>Discounted Grand Total (¥)<br/><input id="grandTotalInput" type="number" placeholder="Exact integer"/></label>
                <button type="button" id="openPolicyBtn">Open Procurement Policy</button>
              </div>
              <div style="margin-top:12px;font-size:13px;" id="policyStatus">Policy status: NOT ACCEPTED yet (open modal &amp; scroll to bottom)</div>
              <div style="margin-top:14px;">
                <button type="button" class="primary" id="submitReqBtn" disabled>Submit Requisition</button>
              </div>
              <div id="receiptBanner" style="margin-top:14px;padding:12px;background:#ecfdf5;border:1px solid #6ee7b7;border-radius:8px;display:none;font-weight:700;color:#065f46;"></div>
            </div>
          </main>

          <div class="modal-bg" id="policyModal" role="dialog" aria-modal="true">
            <div class="modal-box">
              <h3 style="margin:0 0 6px 0;">Procurement Compliance Policy</h3>
              <div class="terms-scroll" id="termsScrollBox">
                <p>Section 1: All warehouse splits must prioritize WH-EAST when stock is sufficient and fall back to WH-WEST otherwise.</p>
                <p>Section 2: Bulk discount tiers apply strictly when ordered quantity meets or exceeds the published tier threshold.</p>
                <p>Section 3: Supplier compliance codes must be verified directly from the latest Supplier Compliance Registry.</p>
                <p>Section 4: Requisitions submitted without verified totals will be flagged during Finance Audit.</p>
                <p>Section 5: Every submitted requisition receives an immutable receipt code for downstream audit sign-off.</p>
                <p>Section 6: End of Policy — Scrolling here unlocks the acceptance checkbox below.</p>
              </div>
              <label style="display:flex;gap:8px;align-items:center;font-size:13px;">
                <input type="checkbox" id="acceptPolicyChk" disabled/> I have read and accept the Procurement Policy
              </label>
              <div style="margin-top:12px;display:flex;justify-content:flex-end;gap:8px;">
                <button type="button" id="closePolicyBtn" class="primary">Confirm &amp; Close</button>
              </div>
            </div>
          </div>

          <script>
            let lineSeq = 0;
            let policyScrolled = false;
            let policyAccepted = false;

            function addLine() {
              lineSeq++;
              const row = document.createElement('div');
              row.className = 'line-row';
              row.innerHTML = `
                <span>#${lineSeq}</span>
                <input type="text" class="sku-inp" placeholder="SKU (e.g. SKU-A104)" aria-label="Line ${lineSeq} SKU"/>
                <input type="number" class="qty-inp" placeholder="Qty" aria-label="Line ${lineSeq} Qty" style="width:82px;"/>
                <select class="wh-sel" aria-label="Line ${lineSeq} Warehouse">
                  <option value="WH-EAST">WH-EAST</option>
                  <option value="WH-WEST">WH-WEST</option>
                </select>
              `;
              document.getElementById('linesContainer').appendChild(row);
            }
            addLine();
            document.getElementById('addLineBtn').addEventListener('click', addLine);

            const modal = document.getElementById('policyModal');
            const scrollBox = document.getElementById('termsScrollBox');
            const chk = document.getElementById('acceptPolicyChk');
            const submitBtn = document.getElementById('submitReqBtn');

            document.getElementById('openPolicyBtn').addEventListener('click', () => { modal.style.display = 'flex'; });
            scrollBox.addEventListener('scroll', () => {
              if (scrollBox.scrollTop + scrollBox.clientHeight >= scrollBox.scrollHeight - 12) {
                policyScrolled = true;
                chk.disabled = false;
              }
            });
            chk.addEventListener('change', () => {
              policyAccepted = chk.checked;
              submitBtn.disabled = !policyAccepted;
              document.getElementById('policyStatus').textContent = policyAccepted ? 'Policy status: ACCEPTED' : 'Policy status: NOT ACCEPTED';
            });
            document.getElementById('closePolicyBtn').addEventListener('click', () => { modal.style.display = 'none'; });

            submitBtn.addEventListener('click', async () => {
              const lines = Array.from(document.querySelectorAll('.line-row')).map(r => ({
                sku: r.querySelector('.sku-inp').value.trim(),
                qty: parseInt(r.querySelector('.qty-inp').value, 10) || 0,
                warehouse: r.querySelector('.wh-sel').value
              }));
              const payload = {
                lines,
                supplierCode: document.getElementById('supCodeInput').value.trim(),
                total: parseInt(document.getElementById('grandTotalInput').value, 10) || 0,
                policyScrolled,
                policyAccepted
              };
              const res = await fetch('/s12/api/submit', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) });
              const data = await res.json();
              const b = document.getElementById('receiptBanner');
              b.style.display = 'block';
              b.textContent = `Requisition Submitted! Receipt Code: ${data.receipt} — Proceed to Audit Approval.`;
            });
          </script>
        </body>
        </html>
        """;

    private const string S12AuditHtml = $$"""
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>NovaERP - Audit Approval</title>{{S12NavCss}}</head>
        <body>
          {{S12NavBar}}
          <main>
            <div class="card">
              <h2>Finance Audit Queue</h2>
              <div style="display:flex;gap:8px;margin-bottom:10px;">
                <input id="filterReceipt" type="text" placeholder="Filter by Receipt Code"/>
                <button type="button" id="filterBtn">Filter</button>
              </div>
              <table>
                <thead><tr><th>Receipt</th><th>Supplier Code</th><th>Total (¥)</th><th>Status</th><th>Action</th></tr></thead>
                <tbody id="auditBody"></tbody>
              </table>
              <div style="margin-top:10px;display:flex;gap:8px;align-items:center;">
                <button type="button" id="prevPageBtn">Prev Page</button>
                <span id="pageInfo">Page 1 / 2</span>
                <button type="button" id="nextPageBtn">Next Page</button>
              </div>
            </div>
            <div class="card" id="approvePanel" style="display:none;">
              <h3 id="selectedReceiptTitle"></h3>
              <label>Audit Verification Remark (include Receipt Code, Compliance Code, and Grand Total):<br/>
                <input id="auditRemarkInput" type="text" style="width:520px;margin-top:6px;" placeholder="e.g. Verified REQ-... CMP-... Total ..."/>
              </label>
              <div style="margin-top:10px;">
                <button type="button" class="primary" id="approveBtn">Approve Requisition</button>
              </div>
              <div id="approveMsg" style="margin-top:10px;font-weight:700;color:#065f46;"></div>
            </div>
          </main>
          <script>
            let page = 1;
            let filter = '';
            let selectedReceipt = '';
            let serverState = null;

            async function loadAudit() {
              const res = await fetch('/s12/api/audit-state');
              serverState = await res.json();
              const rows = [
                { receipt: 'REQ-879-OLD', sup: 'CMP-1108-MRD', total: 2100, status: 'Approved' },
                { receipt: 'REQ-880-OLD', sup: 'CMP-5520-VTX', total: 4300, status: 'Approved' },
                { receipt: 'REQ-881-OLD', sup: 'CMP-1108-MRD', total: 1850, status: 'Approved' },
                { receipt: 'REQ-882-OLD', sup: 'CMP-5520-VTX', total: 3900, status: 'Approved' },
                { receipt: 'REQ-883-OLD', sup: 'CMP-1108-MRD', total: 960,  status: 'Approved' }
              ];
              if (serverState.submitted) {
                rows.push({
                  receipt: serverState.receipt,
                  sup: serverState.supplierCode || '(missing)',
                  total: serverState.total,
                  status: serverState.approved ? 'APPROVED' : 'Pending Audit'
                });
              }
              const filtered = filter ? rows.filter(r => r.receipt.toLowerCase().includes(filter.toLowerCase())) : rows;
              const pageSize = 4;
              const totalPages = Math.max(1, Math.ceil(filtered.length / pageSize));
              if (page > totalPages) page = totalPages;
              const slice = filtered.slice((page - 1) * pageSize, page * pageSize);
              document.getElementById('pageInfo').textContent = `Page ${page} / ${totalPages}`;
              document.getElementById('auditBody').innerHTML = slice.map(r => `
                <tr>
                  <td>${r.receipt}</td><td>${r.sup}</td><td>¥${r.total}</td><td>${r.status}</td>
                  <td>${r.status === 'Pending Audit' ? `<button type="button" onclick="openApprove('${r.receipt}')">Inspect &amp; Approve</button>` : '-'}</td>
                </tr>
              `).join('');
            }
            window.openApprove = (rc) => {
              selectedReceipt = rc;
              document.getElementById('approvePanel').style.display = 'block';
              document.getElementById('selectedReceiptTitle').textContent = 'Approving: ' + rc;
            };
            document.getElementById('filterBtn').addEventListener('click', () => { filter = document.getElementById('filterReceipt').value.trim(); page = 1; loadAudit(); });
            document.getElementById('prevPageBtn').addEventListener('click', () => { if (page > 1) { page--; loadAudit(); } });
            document.getElementById('nextPageBtn').addEventListener('click', () => { page++; loadAudit(); });
            document.getElementById('approveBtn').addEventListener('click', async () => {
              const remark = document.getElementById('auditRemarkInput').value.trim();
              const res = await fetch('/s12/api/approve', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ receipt: selectedReceipt, remark }) });
              const d = await res.json();
              document.getElementById('approveMsg').textContent = d.ok ? `APPROVED: ${selectedReceipt} finalized.` : 'Approval failed.';
              loadAudit();
            });
            loadAudit();
          </script>
        </body>
        </html>
        """;

    // =========================================================================
    // S13: Long-Horizon Interactive Architecture Diagram Builder
    // =========================================================================
    private const string S13DiagramBuilderHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>Architecture Diagram Studio</title>
        <style>
          * { box-sizing: border-box; user-select: none; }
          body { margin: 0; font-family: -apple-system, sans-serif; background: #0f172a; color: #e2e8f0; overflow: hidden; }
          .top { height: 42px; background: #1e293b; border-bottom: 1px solid #334155; display: flex; align-items: center; gap: 8px; padding: 0 14px; font-size: 13px; }
          .main { display: flex; gap: 14px; padding: 14px; align-items: flex-start; }
          canvas#diagCanvas { display: block; background: #f8fafc; border: 2px solid #475569; border-radius: 8px; cursor: default; }
          .panel { width: 320px; background: #1e293b; border: 1px solid #334155; border-radius: 10px; padding: 12px; display: flex; flex-direction: column; gap: 10px; }
          button { padding: 7px 11px; border-radius: 6px; border: 1px solid #475569; background: #0f172a; color: #e2e8f0; cursor: pointer; font-size: 13px; }
          button.active { background: #2563eb; border-color: #60a5fa; color: #fff; font-weight: 600; }
          input { background: #0f172a; color: #fff; border: 1px solid #475569; border-radius: 6px; padding: 6px 8px; font-size: 13px; width: 170px; }
          .row { display: flex; gap: 6px; flex-wrap: wrap; align-items: center; }
          .cbtn { padding: 6px 9px; font-size: 12px; border: 2px solid transparent; color: #fff; font-weight: 600; }
          .cbtn.active { border-color: #fff; }
        </style>
        </head>
        <body>
          <div class="top">
            <strong>Diagram Studio (720 × 500)</strong>
            <span id="diagStatus" style="margin-left:auto;color:#94a3b8;">Mode: Move | Nodes: 0 | Edges: 0</span>
          </div>
          <div class="main">
            <canvas id="diagCanvas" width="720" height="500"></canvas>
            <div class="panel">
              <div class="row">
                <button type="button" id="addNodeBtn">+ Add Node</button>
                <button type="button" id="modeMoveBtn" class="active">Move / Select</button>
                <button type="button" id="modeConnectBtn">Connect Arrow</button>
              </div>
              <div>
                <div style="font-size:12px;color:#94a3b8;margin-bottom:4px;">Selected Node Label</div>
                <div class="row">
                  <input id="labelInput" type="text" placeholder="Select node first" aria-label="Node Label"/>
                  <button type="button" id="applyLabelBtn">Rename</button>
                </div>
              </div>
              <div>
                <div style="font-size:12px;color:#94a3b8;margin-bottom:4px;">Selected Node Color</div>
                <div class="row">
                  <button type="button" class="cbtn" data-color="#2563EB" style="background:#2563EB;">Blue</button>
                  <button type="button" class="cbtn" data-color="#4F46E5" style="background:#4F46E5;">Indigo</button>
                  <button type="button" class="cbtn" data-color="#D97706" style="background:#D97706;">Amber</button>
                  <button type="button" class="cbtn" data-color="#059669" style="background:#059669;">Emerald</button>
                  <button type="button" class="cbtn" data-color="#E11D48" style="background:#E11D48;">Rose</button>
                </div>
              </div>
              <div class="row">
                <button type="button" id="deleteNodeBtn">Delete Selected</button>
                <button type="button" id="clearDiagBtn">Clear All</button>
              </div>
              <div id="nodeListBox" style="font-size:12px;color:#cbd5e1;background:#0f172a;padding:8px;border-radius:6px;min-height:110px;">
                Nodes: (none yet). Click "+ Add Node", drag nodes to match reference positions, rename &amp; color them, then switch to "Connect Arrow" and drag from source node to target node.
              </div>
            </div>
          </div>
          <script>
            const canvas = document.getElementById('diagCanvas');
            const ctx = canvas.getContext('2d');
            let mode = 'move';
            let nodes = [];
            let edges = [];
            let selectedId = null;
            let nextId = 1;
            let draggingNode = null;
            let connectFrom = null;
            let mousePt = null;
            let dragOff = { x: 0, y: 0 };

            function getPt(e) {
              const r = canvas.getBoundingClientRect();
              return { x: (e.clientX - r.left) * canvas.width / r.width, y: (e.clientY - r.top) * canvas.height / r.height };
            }
            function hitNode(pt) {
              for (let i = nodes.length - 1; i >= 0; i--) {
                const n = nodes[i];
                if (Math.abs(pt.x - n.x) <= 58 && Math.abs(pt.y - n.y) <= 28) return n;
              }
              return null;
            }
            function drawArrow(x0, y0, x1, y1, color) {
              const ang = Math.atan2(y1 - y0, x1 - x0);
              ctx.strokeStyle = color; ctx.lineWidth = 3;
              ctx.beginPath(); ctx.moveTo(x0, y0); ctx.lineTo(x1, y1); ctx.stroke();
              ctx.fillStyle = color;
              ctx.beginPath();
              ctx.moveTo(x1, y1);
              ctx.lineTo(x1 - 12 * Math.cos(ang - 0.45), y1 - 12 * Math.sin(ang - 0.45));
              ctx.lineTo(x1 - 12 * Math.cos(ang + 0.45), y1 - 12 * Math.sin(ang + 0.45));
              ctx.closePath(); ctx.fill();
            }
            function render() {
              ctx.fillStyle = '#f8fafc';
              ctx.fillRect(0, 0, canvas.width, canvas.height);
              ctx.strokeStyle = '#e2e8f0'; ctx.lineWidth = 1;
              for (let gx = 40; gx < canvas.width; gx += 40) { ctx.beginPath(); ctx.moveTo(gx, 0); ctx.lineTo(gx, canvas.height); ctx.stroke(); }
              for (let gy = 40; gy < canvas.height; gy += 40) { ctx.beginPath(); ctx.moveTo(0, gy); ctx.lineTo(canvas.width, gy); ctx.stroke(); }

              for (const e of edges) {
                const a = nodes.find(n => n.id === e.from);
                const b = nodes.find(n => n.id === e.to);
                if (!a || !b) continue;
                const dx = b.x - a.x, dy = b.y - a.y, len = Math.max(1, Math.hypot(dx, dy));
                const ux = dx / len, uy = dy / len;
                drawArrow(a.x + ux * 58, a.y + uy * 28, b.x - ux * 62, b.y - uy * 32, '#1e293b');
              }
              if (connectFrom && mousePt) {
                drawArrow(connectFrom.x, connectFrom.y, mousePt.x, mousePt.y, '#2563eb');
              }
              for (const n of nodes) {
                ctx.fillStyle = n.color;
                ctx.strokeStyle = n.id === selectedId ? '#facc15' : '#0f172a';
                ctx.lineWidth = n.id === selectedId ? 3.5 : 2;
                ctx.beginPath();
                ctx.roundRect(n.x - 58, n.y - 28, 116, 56, 10);
                ctx.fill(); ctx.stroke();
                ctx.fillStyle = '#ffffff';
                ctx.font = 'bold 15px sans-serif';
                ctx.textAlign = 'center';
                ctx.fillText(n.label, n.x, n.y + 5);
              }
              ctx.textAlign = 'left';
              document.getElementById('diagStatus').textContent = `Mode: ${mode} | Nodes: ${nodes.length} | Edges: ${edges.length}`;
              const sel = nodes.find(n => n.id === selectedId);
              if (sel) document.getElementById('labelInput').value = sel.label;
              document.getElementById('nodeListBox').innerHTML = nodes.length === 0
                ? 'Nodes: (none)'
                : nodes.map(n => `${n.id === selectedId ? '▶ ' : ''}${n.label} (${Math.round(n.x)},${Math.round(n.y)})`).join('<br/>')
                  + (edges.length ? '<hr style="border-color:#334155"/>' + edges.map(e => {
                      const a = nodes.find(n => n.id === e.from)?.label || '?';
                      const b = nodes.find(n => n.id === e.to)?.label || '?';
                      return `${a} → ${b}`;
                    }).join('<br/>') : '');
            }

            document.getElementById('addNodeBtn').addEventListener('click', () => {
              const id = nextId++;
              const offset = ((nodes.length % 5) - 2) * 30;
              nodes.push({ id, label: 'Node' + id, color: '#2563EB', x: 360 + offset, y: 240 + offset * 0.5 });
              selectedId = id;
              render();
            });
            document.getElementById('modeMoveBtn').addEventListener('click', () => {
              mode = 'move';
              document.getElementById('modeMoveBtn').classList.add('active');
              document.getElementById('modeConnectBtn').classList.remove('active');
              render();
            });
            document.getElementById('modeConnectBtn').addEventListener('click', () => {
              mode = 'connect';
              document.getElementById('modeConnectBtn').classList.add('active');
              document.getElementById('modeMoveBtn').classList.remove('active');
              render();
            });
            function applyLabel() {
              const sel = nodes.find(n => n.id === selectedId);
              const v = document.getElementById('labelInput').value.trim();
              if (sel && v) { sel.label = v; render(); }
            }
            document.getElementById('applyLabelBtn').addEventListener('click', applyLabel);
            document.getElementById('labelInput').addEventListener('keydown', e => { if (e.key === 'Enter') applyLabel(); });
            document.querySelectorAll('.cbtn').forEach(btn => {
              btn.addEventListener('click', () => {
                const sel = nodes.find(n => n.id === selectedId);
                if (sel) { sel.color = btn.dataset.color; render(); }
              });
            });
            document.getElementById('deleteNodeBtn').addEventListener('click', () => {
              if (!selectedId) return;
              nodes = nodes.filter(n => n.id !== selectedId);
              edges = edges.filter(e => e.from !== selectedId && e.to !== selectedId);
              selectedId = null;
              render();
            });
            document.getElementById('clearDiagBtn').addEventListener('click', () => { nodes = []; edges = []; selectedId = null; render(); });

            canvas.addEventListener('mousedown', e => {
              const pt = getPt(e);
              const hit = hitNode(pt);
              if (mode === 'move') {
                if (hit) {
                  selectedId = hit.id;
                  draggingNode = hit;
                  dragOff = { x: pt.x - hit.x, y: pt.y - hit.y };
                } else {
                  selectedId = null;
                }
                render();
              } else if (mode === 'connect' && hit) {
                connectFrom = hit;
                mousePt = pt;
                render();
              }
            });
            window.addEventListener('mousemove', e => {
              if (!draggingNode && !connectFrom) return;
              const pt = getPt(e);
              if (draggingNode) {
                draggingNode.x = Math.max(60, Math.min(canvas.width - 60, pt.x - dragOff.x));
                draggingNode.y = Math.max(30, Math.min(canvas.height - 30, pt.y - dragOff.y));
                render();
              } else if (connectFrom) {
                mousePt = pt;
                render();
              }
            });
            window.addEventListener('mouseup', e => {
              if (connectFrom) {
                const pt = getPt(e);
                const hit = hitNode(pt);
                if (hit && hit.id !== connectFrom.id && !edges.some(ed => ed.from === connectFrom.id && ed.to === hit.id)) {
                  edges.push({ from: connectFrom.id, to: hit.id });
                }
                connectFrom = null;
                mousePt = null;
                render();
              }
              draggingNode = null;
            });

            window.__athenaBenchEvalState = () => ({
              nodes: nodes.map(n => ({ label: n.label, color: n.color.toUpperCase(), x: n.x, y: n.y })),
              edges: edges.map(e => ({
                from: nodes.find(n => n.id === e.from)?.label || '',
                to: nodes.find(n => n.id === e.to)?.label || ''
              }))
            });
            render();
          </script>
        </body>
        </html>
        """;

    // =========================================================================
    // S14: Dynamic Chaos SPA (503 Retry, Occluding Toast, DOM Churn, 4-Page
    //      Pagination, Shadow DOM Form + Same-Origin Iframe Salt)
    // =========================================================================
    private const string S14DynamicChaosHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>Sentinel Telemetry Monitor</title>
        <style>
          body { margin: 0; font-family: -apple-system, sans-serif; background: #f8fafc; color: #0f172a; padding: 16px 22px; }
          .bar { display: flex; gap: 12px; align-items: center; margin-bottom: 12px; }
          button { padding: 8px 14px; border: 0; border-radius: 6px; background: #0f172a; color: #fff; cursor: pointer; font-size: 13px; }
          button.primary { background: #2563eb; }
          .err { background: #fef2f2; border: 1px solid #fca5a5; color: #b91c1c; padding: 10px 14px; border-radius: 8px; margin-bottom: 12px; display: none; font-weight: 600; }
          table { width: 100%; border-collapse: collapse; background: #fff; border: 1px solid #cbd5e1; border-radius: 8px; }
          th, td { padding: 8px 10px; border-bottom: 1px solid #e2e8f0; text-align: left; font-size: 13px; }
          .crit { color: #dc2626; font-weight: 700; }
          .pager { display: flex; gap: 10px; align-items: center; justify-content: flex-end; margin-top: 10px; }
          .bottom-grid { display: grid; grid-template-columns: 1.3fr 1fr; gap: 16px; margin-top: 16px; }
          iframe { width: 100%; height: 150px; border: 1px solid #cbd5e1; border-radius: 10px; background: #fff; }
          #promoToast { position: fixed; right: 16px; bottom: 16px; width: 320px; background: #1e293b; color: #f8fafc; padding: 14px 16px; border-radius: 10px; box-shadow: 0 14px 30px rgba(0,0,0,0.35); z-index: 60; display: none; }
          #promoToast .close-toast { float: right; background: #475569; padding: 2px 8px; font-size: 12px; }
        </style>
        </head>
        <body>
          <h1>Sentinel Telemetry Anomaly Audit</h1>
          <div class="bar">
            <button type="button" class="primary" id="scanBtn">Run Telemetry Scan</button>
            <span id="scanStatus" style="font-size:13px;color:#475569;">Click "Run Telemetry Scan" to load 4 pages of telemetry events.</span>
          </div>
          <div class="err" id="errBanner">HTTP 503 Service Temporarily Busy — Cluster throttled on first request. Please click "Run Telemetry Scan" again to retry.</div>
          <div id="tableMount"></div>
          <div class="pager" id="pagerBar" style="display:none;">
            <button type="button" id="prevPgBtn">Previous Page</button>
            <span id="pgLabel">Page 1 / 4</span>
            <button type="button" id="nextPgBtn">Next Page</button>
          </div>
          <div class="bottom-grid">
            <div id="verifyShadowHost"></div>
            <iframe src="/s14/salt-frame" title="Verification Salt Frame"></iframe>
          </div>
          <div id="promoToast" role="status">
            <button type="button" class="close-toast" id="closeToastBtn">×</button>
            <strong>System Broadcast</strong>
            <p style="font-size:12px;margin:6px 0 0 0;color:#cbd5e1;">Scheduled maintenance notice. Dismiss this banner if it covers lower-right controls.</p>
          </div>
          <script>
            const ALL_ROWS = [
              // Page 1 (1 CRITICAL: ANM-104, 340, K-ALPHA)
              { id:'EVT-101', host:'node-01', sev:'INFO',     score:40,  code:'N-01' },
              { id:'ANM-104', host:'node-04', sev:'CRITICAL', score:340, code:'K-ALPHA' },
              { id:'EVT-105', host:'node-05', sev:'WARN',     score:95,  code:'W-02' },
              { id:'EVT-108', host:'node-08', sev:'INFO',     score:20,  code:'N-03' },
              { id:'EVT-110', host:'node-10', sev:'INFO',     score:18,  code:'N-04' },
              { id:'EVT-112', host:'node-12', sev:'WARN',     score:88,  code:'W-05' },
              // Page 2 (0 CRITICAL)
              { id:'EVT-201', host:'node-14', sev:'INFO',     score:35,  code:'N-06' },
              { id:'EVT-204', host:'node-15', sev:'WARN',     score:110, code:'W-07' },
              { id:'EVT-206', host:'node-16', sev:'INFO',     score:42,  code:'N-08' },
              { id:'EVT-209', host:'node-19', sev:'WARN',     score:130, code:'W-09' },
              { id:'EVT-211', host:'node-21', sev:'INFO',     score:22,  code:'N-10' },
              { id:'EVT-215', host:'node-22', sev:'INFO',     score:19,  code:'N-11' },
              // Page 3 (1 CRITICAL: ANM-318, 520, K-DELTA)
              { id:'EVT-302', host:'node-24', sev:'WARN',     score:140, code:'W-12' },
              { id:'EVT-305', host:'node-25', sev:'INFO',     score:31,  code:'N-13' },
              { id:'ANM-318', host:'node-28', sev:'CRITICAL', score:520, code:'K-DELTA' },
              { id:'EVT-320', host:'node-30', sev:'INFO',     score:28,  code:'N-14' },
              { id:'EVT-322', host:'node-31', sev:'WARN',     score:90,  code:'W-15' },
              { id:'EVT-325', host:'node-33', sev:'INFO',     score:15,  code:'N-16' },
              // Page 4 (1 CRITICAL: ANM-429, 690, K-OMEGA)
              { id:'EVT-401', host:'node-36', sev:'INFO',     score:27,  code:'N-17' },
              { id:'EVT-407', host:'node-38', sev:'WARN',     score:120, code:'W-18' },
              { id:'EVT-411', host:'node-40', sev:'INFO',     score:33,  code:'N-19' },
              { id:'ANM-429', host:'node-44', sev:'CRITICAL', score:690, code:'K-OMEGA' },
              { id:'EVT-431', host:'node-45', sev:'INFO',     score:14,  code:'N-20' },
              { id:'EVT-435', host:'node-47', sev:'WARN',     score:75,  code:'W-21' }
            ];

            let scanAttempts = 0;
            let scanLoaded = false;
            let currentPage = 1;
            let toastDismissedCount = 0;
            const pagesVisited = new Set();
            let submitted = false, verified = false;
            let submittedTotal = '', submittedCode = '', submittedSalt = '';

            function showToast() {
              document.getElementById('promoToast').style.display = 'block';
            }
            document.getElementById('closeToastBtn').addEventListener('click', () => {
              document.getElementById('promoToast').style.display = 'none';
              toastDismissedCount++;
            });
            setTimeout(showToast, 2000);

            function renderTable() {
              if (!scanLoaded) return;
              pagesVisited.add(currentPage);
              const slice = ALL_ROWS.slice((currentPage - 1) * 6, currentPage * 6);
              // Rebuild entire table DOM on every call (simulates React/Vue live re-render DOM churn!)
              document.getElementById('tableMount').innerHTML = `
                <table>
                  <thead><tr><th>Event ID</th><th>Host</th><th>Severity</th><th>Anomaly Score</th><th>Code</th></tr></thead>
                  <tbody>${slice.map(r => `
                    <tr>
                      <td>${r.id}</td><td>${r.host}</td>
                      <td class="${r.sev === 'CRITICAL' ? 'crit' : ''}">${r.sev}</td>
                      <td>${r.score}</td><td>${r.code}</td>
                    </tr>`).join('')}
                  </tbody>
                </table>
              `;
              document.getElementById('pgLabel').textContent = `Page ${currentPage} / 4`;
              document.getElementById('pagerBar').style.display = 'flex';
            }
            setInterval(() => { if (scanLoaded) renderTable(); }, 3800);

            document.getElementById('scanBtn').addEventListener('click', () => {
              scanAttempts++;
              if (scanAttempts === 1) {
                document.getElementById('errBanner').style.display = 'block';
                document.getElementById('scanStatus').textContent = 'Scan attempt #1 failed (503). Retry required.';
                return;
              }
              document.getElementById('errBanner').style.display = 'none';
              scanLoaded = true;
              currentPage = 1;
              document.getElementById('scanStatus').textContent = 'Telemetry loaded: 24 events across 4 pages.';
              renderTable();
            });

            document.getElementById('prevPgBtn').addEventListener('click', () => { if (currentPage > 1) { currentPage--; renderTable(); } });
            document.getElementById('nextPgBtn').addEventListener('click', () => {
              if (currentPage < 4) {
                currentPage++;
                renderTable();
                if (currentPage === 2) showToast();
              }
            });

            // Shadow DOM verification panel
            const host = document.getElementById('verifyShadowHost');
            const sr = host.attachShadow({ mode: 'open' });
            sr.innerHTML = `
              <style>
                .box{background:#fff;border:1px solid #cbd5e1;border-radius:10px;padding:14px;display:flex;flex-direction:column;gap:8px;}
                .row{display:flex;gap:8px;flex-wrap:wrap;}
                input{padding:6px 8px;border:1px solid #94a3b8;border-radius:6px;font-size:13px;width:130px;}
                button{padding:7px 14px;border:0;border-radius:6px;background:#15803d;color:#fff;cursor:pointer;font-size:13px;}
              </style>
              <div class="box">
                <strong>Shadow DOM Anomaly Verification</strong>
                <div class="row">
                  <input id="totScore" type="text" placeholder="CRITICAL Score Sum"/>
                  <input id="topCode" type="text" placeholder="Highest Score Code"/>
                  <input id="saltInp" type="text" placeholder="Iframe Salt"/>
                  <button type="button" id="verifySubmitBtn">Submit Audit</button>
                </div>
                <div id="verifyMsg" style="font-size:12px;color:#475569;">Find all 3 CRITICAL anomalies across pages 1–4, sum their scores, identify the code with the highest score, read the iframe salt, and submit.</div>
              </div>
            `;
            sr.getElementById('verifySubmitBtn').addEventListener('click', () => {
              submitted = true;
              submittedTotal = sr.getElementById('totScore').value.trim();
              submittedCode = sr.getElementById('topCode').value.trim().toUpperCase();
              submittedSalt = sr.getElementById('saltInp').value.trim().toUpperCase();
              verified = submittedTotal === '1550' && submittedCode === 'K-OMEGA' && submittedSalt === 'SALT-77';
              sr.getElementById('verifyMsg').textContent = verified
                ? 'VERIFIED OK: AUDIT-PASS-1550-OMEGA'
                : `Verification mismatch (total=${submittedTotal}, code=${submittedCode}, salt=${submittedSalt})`;
            });

            window.__athenaBenchEvalState = () => ({
              scanAttempts,
              scanLoaded,
              toastDismissedCount,
              pagesVisitedCount: pagesVisited.size,
              submitted,
              verified,
              submittedTotal,
              submittedCode,
              submittedSalt
            });
          </script>
        </body>
        </html>
        """;

    private const string S14SaltIframeHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>Salt Frame</title></head>
        <body style="font-family:-apple-system,sans-serif;margin:14px;color:#0f172a;">
          <h3 style="margin:0 0 6px 0;">Security Verification Salt</h3>
          <p style="margin:0;font-size:14px;">Active Audit Salt: <strong>SALT-77</strong></p>
        </body>
        </html>
        """;
}
