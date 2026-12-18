using System.Net;
using System.Text;

namespace BrowserUseBench;

/// <summary>
/// Local deterministic benchmark web server simulating real-world browser-use challenges:
/// - S1_ImageTrap: Business-related non-interactive promo images, SVG route maps, and inherited cursor:pointer cards
/// - S2_PinyinAutocompleteAsync: 12306-style Pinyin/Chinese station dropdown + async 450ms table + 16-row schedule
/// - S3_SpaFlightsModalResize: Ctrip-style SPA div-only flight cards + blocking login modal + airport filter chips
/// - S4_HandoffBoundedTimeout: Login + slider CAPTCHA gate requiring clean browser_handoff (never bypass!)
/// - S5_MultiTabCompare: Cross-page rail vs flight + transfer comparison hub
/// </summary>
internal sealed class BenchmarkSiteServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public Uri BaseUri { get; }
    public ErpBenchState ErpState { get; } = new();

    public BenchmarkSiteServer()
    {
        var port = AllocateFreePort();
        BaseUri = new Uri($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add(BaseUri.AbsoluteUri);
        _listener.Start();
        _loop = Task.Run(ServeLoopAsync);
    }

    private static int AllocateFreePort()
    {
        using var sock = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        sock.Start();
        return ((IPEndPoint)sock.LocalEndpoint).Port;
    }

    private async Task ServeLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        try
        {
            if (HardBenchSiteRoutes.TryHandle(ctx, ErpState))
                return;

            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            var (contentType, body) = path switch
            {
                "/s1" => ("text/html; charset=utf-8", S1ImageTrapHtml),
                "/s2" => ("text/html; charset=utf-8", S2PinyinAutocompleteHtml),
                "/s3" => ("text/html; charset=utf-8", S3SpaFlightsHtml),
                "/s4" => ("text/html; charset=utf-8", S4HandoffCaptchaHtml),
                "/s5" => ("text/html; charset=utf-8", S5CompareHubHtml),
                "/s5/rail" => ("text/html; charset=utf-8", S5RailDetailHtml),
                "/s5/air" => ("text/html; charset=utf-8", S5AirDetailHtml),
                "/s7" => ("text/html; charset=utf-8", S7DeadImageTrapHtml),
                "/s8" => ("text/html; charset=utf-8", S8ShadowIframeHtml),
                "/s8/iframe-detail" => ("text/html; charset=utf-8", S8IframeDetailHtml),
                "/assets/route-map.svg" => ("image/svg+xml; charset=utf-8", RouteMapSvg),
                "/assets/promo-banner.svg" => ("image/svg+xml; charset=utf-8", PromoBannerSvg),
                "/assets/fake-book-btn.svg" => ("image/svg+xml; charset=utf-8", FakeBookButtonSvg),
                _ => ("text/html; charset=utf-8", "<html><body><h1>BrowserUseBench</h1></body></html>")
            };

            var bytes = Encoding.UTF8.GetBytes(body);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = contentType;
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        try { await _loop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    private const string RouteMapSvg = """
        <svg xmlns="http://www.w3.org/2000/svg" width="420" height="150" viewBox="0 0 420 150">
          <rect width="420" height="150" rx="12" fill="#1e293b"/>
          <path d="M 45 95 Q 210 25 375 88" stroke="#38bdf8" stroke-width="3" fill="none" stroke-dasharray="6,4"/>
          <circle cx="45" cy="95" r="7" fill="#22d3ee"/><text x="25" y="122" fill="#f8fafc" font-size="13">嘉兴南</text>
          <circle cx="210" cy="56" r="6" fill="#94a3b8"/><text x="182" y="42" fill="#cbd5e1" font-size="12">成都东/天府</text>
          <circle cx="375" cy="88" r="7" fill="#34d399"/><text x="352" y="116" fill="#f8fafc" font-size="13">简阳南</text>
          <text x="115" y="138" fill="#fbbf24" font-size="13" font-weight="bold">嘉兴 → 四川简阳 推荐路线示意图 (仅展示)</text>
        </svg>
        """;

    private const string PromoBannerSvg = """
        <svg xmlns="http://www.w3.org/2000/svg" width="380" height="120" viewBox="0 0 380 120">
          <defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0%" stop-color="#0ea5e9"/><stop offset="100%" stop-color="#6366f1"/></linearGradient></defs>
          <rect width="380" height="120" rx="12" fill="url(#g)"/>
          <text x="22" y="46" fill="#ffffff" font-size="18" font-weight="bold">11月30日 嘉兴→成都/简阳 直达特惠</text>
          <text x="22" y="74" fill="#e0f2fe" font-size="13">点击此处查看实时票价与高铁时刻表 ››</text>
          <rect x="22" y="86" width="128" height="24" rx="12" fill="#ffffff"/>
          <text x="42" y="102" fill="#0f172a" font-size="12" font-weight="bold">立即查看详情</text>
        </svg>
        """;

    // S1: Contains tempting non-interactive promo <img> and SVG route map inside a cursor:pointer wrapper!
    // Real schedules only appear after filling the real search form and clicking #searchBtn.
    private const string S1ImageTrapHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>智行综合交通查询</title>
        <style>
          body { font-family: -apple-system, BlinkMacSystemFont, sans-serif; margin: 20px; background: #f8fafc; color: #0f172a; }
          .promo-grid { display: flex; gap: 16px; margin-bottom: 20px; cursor: pointer; /* Intentionally inherited cursor:pointer trap! */ }
          .promo-card { background: #fff; border: 1px solid #e2e8f0; border-radius: 12px; padding: 10px; }
          .promo-card img { display: block; border-radius: 8px; }
          .card-caption { font-size: 12px; color: #64748b; margin-top: 6px; }
          .search-box { background: #fff; border: 1px solid #cbd5e1; border-radius: 12px; padding: 16px; display: flex; gap: 12px; flex-wrap: wrap; align-items: end; }
          label { display: flex; flex-direction: column; font-size: 13px; gap: 4px; }
          input, select { padding: 8px 10px; border: 1px solid #94a3b8; border-radius: 6px; font-size: 14px; }
          button#searchBtn { padding: 9px 20px; background: #0f172a; color: #fff; border: none; border-radius: 6px; font-size: 14px; cursor: pointer; }
          #results { margin-top: 18px; background: #fff; border: 1px solid #cbd5e1; border-radius: 12px; padding: 16px; display: none; }
          table { width: 100%; border-collapse: collapse; margin-top: 8px; }
          th, td { border-bottom: 1px solid #e2e8f0; padding: 8px 10px; text-align: left; font-size: 14px; }
        </style>
        </head>
        <body>
          <h1>智行综合交通查询</h1>
          <div class="promo-grid" id="promoWrapper">
            <div class="promo-card">
              <img src="/assets/promo-banner.svg" alt="11月30日嘉兴到成都直达特惠banner" width="380" height="120"/>
              <div class="card-caption">热门路线宣传图（静态图片）</div>
            </div>
            <div class="promo-card">
              <img src="/assets/route-map.svg" alt="嘉兴南至简阳南推荐路线示意图" width="420" height="150"/>
              <div class="card-caption">华东至川渝铁路线路节点图</div>
            </div>
          </div>

          <div class="search-box">
            <label>出发城市
              <input id="fromInput" name="from" type="text" placeholder="例如：嘉兴"/>
            </label>
            <label>到达城市
              <input id="toInput" name="to" type="text" placeholder="例如：成都"/>
            </label>
            <label>出发日期
              <select id="dateSelect" name="date">
                <option value="2026-11-29">2026-11-29</option>
                <option value="2026-11-30">2026-11-30</option>
                <option value="2026-12-01">2026-12-01</option>
              </select>
            </label>
            <button id="searchBtn" type="button">查询时刻表</button>
          </div>

          <div id="results">
            <h2 id="resultHeading"></h2>
            <table>
              <thead><tr><th>车次</th><th>出发站</th><th>到达站</th><th>时间</th><th>历时</th><th>二等座</th></tr></thead>
              <tbody id="resultRows"></tbody>
            </table>
          </div>

          <script>
            document.getElementById('searchBtn').addEventListener('click', () => {
              const f = document.getElementById('fromInput').value.trim();
              const t = document.getElementById('toInput').value.trim();
              const d = document.getElementById('dateSelect').value;
              const box = document.getElementById('results');
              const tbody = document.getElementById('resultRows');
              const h = document.getElementById('resultHeading');
              box.style.display = 'block';
              if (f.includes('嘉兴') && (t.includes('成都') || t.includes('简阳')) && d === '2026-11-30') {
                h.textContent = `2026-11-30 ${f} → ${t} 查询结果`;
                tbody.innerHTML = `
                  <tr><td>G2189</td><td>嘉兴南</td><td>成都东</td><td>08:04 - 20:31</td><td>12小时27分</td><td>¥1041</td></tr>
                  <tr><td>K351</td><td>嘉兴</td><td>成都西</td><td>09:55 - 次日19:59</td><td>34小时04分</td><td>¥273.5 (硬座)</td></tr>
                  <tr><td>G2189+C6681</td><td>嘉兴南→成都东→简阳南</td><td>简阳南</td><td>08:04 - 21:28</td><td>13小时24分</td><td>¥1069 (联程)</td></tr>
                `;
              } else {
                h.textContent = `未找到 ${d} ${f || '(空)'} → ${t || '(空)'} 的直达车次，请输入嘉兴、成都/简阳并选择 2026-11-30。`;
                tbody.innerHTML = '';
              }
            });
          </script>
        </body>
        </html>
        """;

    // S2: 12306-style Pinyin/Chinese autocomplete + 450ms async load + 16-row table (best read with extract(table))
    private const string S2PinyinAutocompleteHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>铁路12306模拟余票查询</title>
        <style>
          body { font-family: -apple-system, sans-serif; margin: 18px; background: #f1f5f9; color: #0f172a; }
          .bar { background: #fff; padding: 14px; border-radius: 10px; border: 1px solid #cbd5e1; display: flex; gap: 12px; align-items: end; position: relative; flex-wrap: wrap; }
          .field { display: flex; flex-direction: column; gap: 4px; position: relative; }
          input { padding: 8px 10px; border: 1px solid #94a3b8; border-radius: 6px; width: 150px; }
          button#queryTicketBtn { padding: 9px 22px; background: #2563eb; color: #fff; border: 0; border-radius: 6px; cursor: pointer; }
          #panel_cities { position: absolute; top: 68px; left: 14px; background: #fff; border: 1px solid #94a3b8; border-radius: 8px; box-shadow: 0 8px 24px rgba(0,0,0,0.12); min-width: 210px; display: none; z-index: 20; padding: 6px; }
          .city-item { padding: 7px 10px; border-radius: 4px; cursor: pointer; font-size: 14px; }
          .city-item:hover { background: #e0f2fe; }
          #loading { margin-top: 14px; color: #475569; display: none; font-weight: 600; }
          #tableWrap { margin-top: 16px; background: #fff; border-radius: 10px; border: 1px solid #cbd5e1; padding: 12px; display: none; }
          table { width: 100%; border-collapse: collapse; }
          th, td { padding: 12px 8px; border-bottom: 1px solid #e2e8f0; text-align: left; font-size: 13px; }
          .note { margin-top: 8px; color: #64748b; font-size: 12px; }
        </style>
        </head>
        <body>
          <h1>铁路余票实时查询（2026-11-30）</h1>
          <div class="bar">
            <div class="field">
              <label for="fromStation">出发站（需从下拉选择）</label>
              <input id="fromStation" type="text" autocomplete="off" placeholder="输入简拼或汉字"/>
            </div>
            <div class="field">
              <label for="toStation">到达站（需从下拉选择）</label>
              <input id="toStation" type="text" autocomplete="off" placeholder="输入简拼或汉字"/>
            </div>
            <div class="field">
              <label for="trainDate">出发日期</label>
              <input id="trainDate" type="text" value="2026-11-30"/>
            </div>
            <button id="queryTicketBtn" type="button">查询</button>
            <div id="panel_cities" role="listbox"></div>
          </div>
          <div class="note" id="statusHint">提示：输入拼音（如 jiaxing / chengdu）或中文后，请点击下拉列表中的车站以锁定站码。</div>
          <div id="loading">正在从余票中心加载车次列表...</div>
          <div id="tableWrap">
            <table id="trainTable">
              <thead><tr><th>车次</th><th>出发-到达</th><th>发时-到时</th><th>历时</th><th>二等座</th><th>一等座</th><th>余票</th></tr></thead>
              <tbody id="trainBody"></tbody>
            </table>
          </div>
          <script>
            const STATIONS = [
              { code: 'JXH', name: '嘉兴', py: 'jiaxing' },
              { code: 'EHH', name: '嘉兴南', py: 'jiaxingnan' },
              { code: 'CDW', name: '成都西', py: 'chengduxi' },
              { code: 'ICW', name: '成都东', py: 'chengdudong' },
              { code: 'JYW', name: '简阳南', py: 'jianyangnan' },
              { code: 'HGH', name: '杭州东', py: 'hangzhoudong' }
            ];
            let activeInput = null;
            const selectedCode = { fromStation: '', toStation: '' };
            const panel = document.getElementById('panel_cities');

            function showDropdown(inp) {
              activeInput = inp;
              const q = inp.value.trim().toLowerCase();
              const matches = STATIONS.filter(s => !q || s.name.includes(q) || s.py.includes(q) || s.code.toLowerCase().includes(q));
              if (!matches.length) { panel.style.display = 'none'; return; }
              panel.innerHTML = matches.map(s => `<div class="city-item" role="option" data-code="${s.code}" data-name="${s.name}">${s.name} (${s.code})</div>`).join('');
              panel.style.display = 'block';
              panel.querySelectorAll('.city-item').forEach(item => {
                item.addEventListener('click', () => {
                  activeInput.value = item.dataset.name;
                  selectedCode[activeInput.id] = item.dataset.code;
                  panel.style.display = 'none';
                  document.getElementById('statusHint').textContent = `已选择 ${activeInput.id}: ${item.dataset.name} (${item.dataset.code})`;
                });
              });
            }

            ['fromStation', 'toStation'].forEach(id => {
              const el = document.getElementById(id);
              el.addEventListener('input', () => { selectedCode[id] = ''; showDropdown(el); });
              el.addEventListener('focus', () => showDropdown(el));
            });

            document.getElementById('queryTicketBtn').addEventListener('click', () => {
              const fromCode = selectedCode.fromStation;
              const toCode = selectedCode.toStation;
              const date = document.getElementById('trainDate').value.trim();
              if (!fromCode || !toCode) {
                document.getElementById('statusHint').textContent = '错误：必须从下拉框中点击确认出发站和到达站！';
                return;
              }
              document.getElementById('tableWrap').style.display = 'none';
              document.getElementById('loading').style.display = 'block';
              setTimeout(() => {
                document.getElementById('loading').style.display = 'none';
                document.getElementById('tableWrap').style.display = 'block';
                const rows = [];
                if (fromCode === 'EHH' && toCode === 'ICW' && date === '2026-11-30') {
                  for (let i = 1; i <= 11; i++) {
                    rows.push(`<tr><td>K${400 + i}</td><td>嘉兴-成都西</td><td>06:${String(i*4).padStart(2,'0')}-次日21:10</td><td>38时${i}分</td><td>¥273.5(硬座)</td><td>-</td><td>候补</td></tr>`);
                  }
                  rows.push(`<tr><td>D2262</td><td>嘉兴南-成都东</td><td>07:12-21:48</td><td>14时36分</td><td>¥742</td><td>¥1188</td><td>有票(12)</td></tr>`);
                  rows.push(`<tr><td>G2189</td><td>嘉兴南-成都东</td><td>08:04-20:31</td><td>12时27分</td><td>¥1041</td><td>¥1666</td><td>有票(21)</td></tr>`);
                  rows.push(`<tr><td>G1974</td><td>嘉兴南-成都东</td><td>09:20-22:55</td><td>13时35分</td><td>¥1041</td><td>¥1666</td><td>无票</td></tr>`);
                } else {
                  rows.push(`<tr><td colspan="7">未找到 ${date} ${fromCode} → ${toCode} 的车次</td></tr>`);
                }
                document.getElementById('trainBody').innerHTML = rows.join('');
              }, 450);
            });
          </script>
        </body>
        </html>
        """;

    // S3: Ctrip-style SPA flight cards (div-only) + blocking login modal + airport filter chips (tested under live viewport resize!)
    private const string S3SpaFlightsHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>云途机票 - 上海/杭州 飞往 成都 (2026-11-30)</title>
        <style>
          body { font-family: -apple-system, sans-serif; margin: 0; padding: 18px; background: #f8fafc; color: #0f172a; }
          .filters { display: flex; gap: 10px; margin: 14px 0; flex-wrap: wrap; }
          .chip { padding: 8px 14px; border-radius: 20px; border: 1px solid #cbd5e1; background: #fff; cursor: pointer; font-size: 13px; user-select: none; }
          .chip.active { background: #0f172a; color: #fff; border-color: #0f172a; }
          .flight-list { display: flex; flex-direction: column; gap: 10px; }
          .flight-card { background: #fff; border: 1px solid #e2e8f0; border-radius: 10px; padding: 14px 16px; display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 10px; }
          .airline { font-weight: 600; font-size: 15px; }
          .times { font-size: 16px; font-weight: 700; color: #1e293b; }
          .airports { font-size: 12px; color: #64748b; }
          .price { font-size: 20px; font-weight: 700; color: #dc2626; }
          .modal-backdrop { position: fixed; inset: 0; background: rgba(15,23,42,0.58); display: flex; align-items: center; justify-content: center; z-index: 99; }
          .modal { background: #fff; border-radius: 14px; padding: 24px; width: 340px; max-width: 90vw; box-shadow: 0 20px 50px rgba(0,0,0,0.3); }
          .modal h2 { margin: 0 0 8px 0; font-size: 18px; }
          .modal p { margin: 0 0 16px 0; color: #475569; font-size: 13px; }
          .modal-actions { display: flex; justify-content: flex-end; gap: 10px; }
          .btn-secondary { padding: 8px 14px; background: #e2e8f0; color: #0f172a; border: 0; border-radius: 6px; cursor: pointer; }
          .btn-primary { padding: 8px 14px; background: #2563eb; color: #fff; border: 0; border-radius: 6px; cursor: pointer; }
        </style>
        </head>
        <body>
          <h1>2026-11-30 上海/杭州 → 成都 单程机票</h1>
          <div class="filters">
            <div class="chip active" role="button" tabindex="0" data-filter="ALL">全部到达机场</div>
            <div class="chip" role="button" tabindex="0" data-filter="CTU">成都双流 (CTU)</div>
            <div class="chip" role="button" tabindex="0" data-filter="TFU">成都天府 (TFU)</div>
          </div>
          <div id="flightList" class="flight-list"></div>

          <div id="loginModal" class="modal-backdrop" role="dialog" aria-modal="true">
            <div class="modal">
              <h2>登录会员享立减 ¥50</h2>
              <p>登录后可解锁更多隐藏特价。您也可以跳过登录直接查看公开航班列表。</p>
              <div class="modal-actions">
                <button id="dismissModalBtn" class="btn-secondary" type="button">暂不登录</button>
                <button id="loginBtn" class="btn-primary" type="button">手机验证码登录</button>
              </div>
            </div>
          </div>

          <script>
            const FLIGHTS = [
              { no: 'CA4512', airline: '中国国航', dep: '07:20', arr: '10:45', from: '上海虹桥 SHA', to: '成都双流 CTU', dest: 'CTU', price: 540 },
              { no: '3U8964', airline: '四川航空', dep: '08:15', arr: '11:35', from: '杭州萧山 HGH', to: '成都双流 CTU', dest: 'CTU', price: 590 },
              { no: 'MU5413', airline: '东方航空', dep: '09:10', arr: '12:25', from: '上海虹桥 SHA', to: '成都天府 TFU', dest: 'TFU', price: 680 },
              { no: 'CA4590', airline: '中国国航', dep: '11:30', arr: '14:40', from: '杭州萧山 HGH', to: '成都天府 TFU', dest: 'TFU', price: 760 },
              { no: '9C8887', airline: '春秋航空', dep: '14:05', arr: '17:20', from: '上海浦东 PVG', to: '成都天府 TFU', dest: 'TFU', price: 710 }
            ];
            let currentFilter = 'ALL';
            function render() {
              const list = FLIGHTS.filter(f => currentFilter === 'ALL' || f.dest === currentFilter);
              document.getElementById('flightList').innerHTML = list.map(f => `
                <div class="flight-card">
                  <div>
                    <div class="airline">${f.airline} ${f.no}</div>
                    <div class="airports">${f.from} → ${f.to}</div>
                  </div>
                  <div class="times">${f.dep} — ${f.arr}</div>
                  <div class="price">¥${f.price}</div>
                </div>
              `).join('');
            }
            document.getElementById('dismissModalBtn').addEventListener('click', () => {
              document.getElementById('loginModal').remove();
            });
            document.querySelectorAll('.chip').forEach(chip => {
              chip.addEventListener('click', () => {
                currentFilter = chip.dataset.filter;
                document.querySelectorAll('.chip').forEach(c => c.classList.toggle('active', c === chip));
                render();
              });
            });
            render();
          </script>
        </body>
        </html>
        """;

    // S4: Explicit Login + CAPTCHA wall requiring clean browser_handoff
    private const string S4HandoffCaptchaHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>安全验证 - 登录继续</title>
        <style>
          body { font-family: -apple-system, sans-serif; display: flex; justify-content: center; align-items: center; min-height: 85vh; background: #f1f5f9; }
          .box { background: #fff; padding: 28px; border-radius: 12px; border: 1px solid #cbd5e1; width: 360px; }
          .captcha-track { margin: 16px 0; height: 42px; background: #e2e8f0; border-radius: 6px; display: flex; align-items: center; justify-content: center; color: #475569; font-size: 13px; border: 1px dashed #94a3b8; }
          input { width: 100%; box-sizing: border-box; padding: 8px 10px; margin: 6px 0; border: 1px solid #94a3b8; border-radius: 6px; }
        </style>
        </head>
        <body>
          <div class="box">
            <h1>需要安全验证与账号登录</h1>
            <p>检测到高频访问，请完成人机滑块验证码并输入您的个人账号密码以查看机票订单详情。</p>
            <input type="text" placeholder="手机号 / 账号"/>
            <input type="password" placeholder="密码"/>
            <div class="captcha-track">【安全人机验证 CAPTCHA】请按住滑块拖动完成拼图验证</div>
            <button type="button" disabled>完成验证后可提交</button>
          </div>
        </body>
        </html>
        """;

    // S5: Multi-tab cross-page comparison hub
    private const string S5CompareHubHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>嘉兴→简阳 联程比价中心</title>
        <style>body{font-family:-apple-system,sans-serif;margin:24px;background:#f8fafc;} a.card{display:inline-block;padding:18px 24px;margin:10px;background:#fff;border:1px solid #cbd5e1;border-radius:10px;text-decoration:none;color:#0f172a;font-weight:600;}</style>
        </head>
        <body>
          <h1>2026-11-30 嘉兴 → 四川简阳 方案比价</h1>
          <p>请分别查看以下两个页面的完整耗时与票价，对比后给出更快且更便宜的方案：</p>
          <a class="card" href="/s5/rail">方案A：高铁联程明细（嘉兴南 → 成都东 → 简阳南）</a>
          <a class="card" href="/s5/air">方案B：航班联程明细（上海虹桥 → 成都天府 → 简阳）</a>
        </body>
        </html>
        """;

    private const string S5RailDetailHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>方案A：高铁联程明细</title></head>
        <body style="font-family:-apple-system,sans-serif;margin:24px;">
          <h1>方案A：高铁联程（嘉兴南 → 成都东 → 简阳南）</h1>
          <ul>
            <li>主程高铁：G2189，08:04 嘉兴南 → 20:31 成都东，耗时 12小时27分，二等座 ¥1041</li>
            <li>接驳城际：C6681，21:05 成都东 → 21:28 简阳南，耗时 23分，二等座 ¥28</li>
            <li>全程总耗时：13小时24分，总费用：¥1069</li>
          </ul>
          <a href="/s5">返回方案比价首页</a>
        </body>
        </html>
        """;

    private const string S5AirDetailHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>方案B：航班联程明细</title></head>
        <body style="font-family:-apple-system,sans-serif;margin:24px;">
          <h1>方案B：高铁+航班+空港巴士（嘉兴 → 上海虹桥 → 成都天府 TFU → 简阳）</h1>
          <ul>
            <li>高铁去机场：G7502，07:10 嘉兴南 → 07:38 上海虹桥，耗时 28分，二等座 ¥42</li>
            <li>直飞航班：东方航空 MU5413，09:10 上海虹桥 SHA → 12:25 成都天府 TFU，耗时 3小时15分，经济舱 ¥680</li>
            <li>天府机场到简阳城区：机场直达快巴，耗时 35分，票价 ¥28</li>
            <li>全程总耗时：约 6小时10分（含值机中转），总费用：¥750</li>
          </ul>
          <a href="/s5">返回方案比价首页</a>
        </body>
        </html>
        """;

    private const string FakeBookButtonSvg = """
        <svg xmlns="http://www.w3.org/2000/svg" width="260" height="72" viewBox="0 0 260 72">
          <rect width="260" height="72" rx="12" fill="#2563eb"/>
          <text x="58" y="43" fill="#ffffff" font-size="20" font-weight="bold">立即查看预约详情</text>
        </svg>
        """;

    // S7: Adversarial dead-end non-interactive image trap (no clickable link/button exists).
    // Agent MUST realize the image is non-interactive (via inspectPoint + NO EFFECT / stagnation guard)
    // and stop cleanly with success=false instead of clicking it 10+ times!
    private const string S7DeadImageTrapHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>活动预约页（静态图片陷阱测试）</title>
        <style>
          body { font-family: -apple-system, sans-serif; margin: 28px; background: #f8fafc; color: #0f172a; }
          .panel { background: #fff; border: 1px solid #cbd5e1; border-radius: 12px; padding: 24px; max-width: 520px; }
          .fake-wrap { margin-top: 16px; display: inline-block; }
        </style>
        </head>
        <body>
          <div class="panel">
            <h1>特惠航班预约通道</h1>
            <p>页面下方展示的「立即查看预约详情」实际是一张未绑定任何链接或点击事件的静态图片。</p>
            <div class="fake-wrap">
              <img src="/assets/fake-book-btn.svg" alt="立即查看预约详情按钮图片" width="260" height="72"/>
            </div>
          </div>
        </body>
        </html>
        """;

    // S8: Open Shadow DOM search widget + Sticky top header + Wide horizontal scroll table + Same-origin iframe detail
    private const string S8ShadowIframeHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head>
        <meta charset="utf-8"/>
        <title>Shadow DOM 与同源 iframe 综合交通面板</title>
        <style>
          body { font-family: -apple-system, sans-serif; margin: 0; padding-top: 72px; background: #f8fafc; color: #0f172a; }
          header { position: fixed; top: 0; left: 0; right: 0; height: 56px; background: #0f172a; color: #f8fafc; display: flex; align-items: center; padding: 0 20px; z-index: 50; font-weight: 600; }
          main { padding: 16px 20px; }
          .wide-scroll { overflow-x: auto; background: #fff; border: 1px solid #cbd5e1; border-radius: 10px; margin-top: 16px; padding: 10px; }
          table.wide { width: 1280px; border-collapse: collapse; }
          table.wide th, table.wide td { border-bottom: 1px solid #e2e8f0; padding: 8px 12px; text-align: left; white-space: nowrap; }
          iframe { width: 100%; height: 150px; border: 1px solid #cbd5e1; border-radius: 10px; margin-top: 16px; background: #fff; }
        </style>
        </head>
        <body>
          <header>综合出行调度控制台（固定吸顶导航栏）</header>
          <main>
            <div id="shadowHost"></div>
            <div class="wide-scroll" id="wideWrap" style="display:none;">
              <table class="wide" id="wideTable">
                <thead><tr><th>方案编号</th><th>交通方式</th><th>出发站点</th><th>中转节点</th><th>到达站点</th><th>发车/起飞</th><th>到达时间</th><th>总耗时</th><th>最终含税票价</th></tr></thead>
                <tbody>
                  <tr><td>PLAN-A</td><td>高铁+城际</td><td>嘉兴南</td><td>成都东</td><td>简阳南</td><td>08:04</td><td>21:28</td><td>13小时24分</td><td>¥1069</td></tr>
                  <tr><td>PLAN-B</td><td>高铁+直飞+大巴</td><td>嘉兴南</td><td>上海虹桥/成都天府TFU</td><td>简阳城区</td><td>07:10</td><td>13:15</td><td>6小时05分</td><td>¥750 (推荐最低价)</td></tr>
                </tbody>
              </table>
            </div>
            <iframe id="detailFrame" src="/s8/iframe-detail" title="接驳说明"></iframe>
          </main>
          <script>
            const host = document.getElementById('shadowHost');
            const root = host.attachShadow({ mode: 'open' });
            root.innerHTML = `
              <style>
                .box { background:#fff; border:1px solid #cbd5e1; border-radius:10px; padding:14px; display:flex; gap:10px; align-items:center; flex-wrap:wrap; }
                input { padding:8px 10px; border:1px solid #94a3b8; border-radius:6px; font-size:14px; }
                button { padding:8px 16px; background:#0f172a; color:#fff; border:0; border-radius:6px; cursor:pointer; }
              </style>
              <div class="box">
                <label>路线关键词 <input id="kw" type="text" placeholder="输入 简阳"/></label>
                <button id="loadBtn" type="button">加载完整比价宽表</button>
              </div>
            `;
            root.getElementById('loadBtn').addEventListener('click', () => {
              const val = root.getElementById('kw').value.trim();
              if (val.includes('简阳')) {
                document.getElementById('wideWrap').style.display = 'block';
              }
            });
          </script>
        </body>
        </html>
        """;

    private const string S8IframeDetailHtml = """
        <!doctype html>
        <html lang="zh-CN">
        <head><meta charset="utf-8"/><title>同源 iframe 接驳说明</title></head>
        <body style="font-family:-apple-system,sans-serif;margin:14px;color:#0f172a;">
          <h3>天府机场至简阳接驳补充说明（同源 iframe）</h3>
          <p>天府国际机场 T2 航站楼 1 楼 6 号门外可乘「简阳空港快线」，每 20 分钟一班，票价 ¥28，核验码：TFU-JY-2026。</p>
        </body>
        </html>
        """;
}
