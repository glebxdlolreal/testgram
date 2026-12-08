using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MyTelegram.MyPortal.Services;

namespace MyTelegram.MyPortal.Views;

/// <summary>
/// Server-side HTML renderer matching modern <c>my.telegram.org</c>'s exact DOM structure, classes,
/// and SVG iconography so <c>my-telegram.css</c> and <c>my-telegram.js</c> work seamlessly.
/// </summary>
public sealed class PortalHtmlRenderer(IOptionsMonitor<PortalOptions> options)
{
    private const string PlanePath =
        "M3.17026167,7.83635602 C5.78750201,6.74265999 7.53273882,6.02162863 8.40597211,5.67326193 C10.8992306,4.67860423 11.2454541,4.53439191 11.5831299,4.52864956 C11.6573986,4.52743168 11.8385417,4.55776042 11.9798438,4.67645833 C12.1211458,4.79515625 12.1635786,4.87206678 12.1755371,4.93908691 C12.1874957,5.00610705 12.1862759,5.21456762 12.1744385,5.3338623 C12.0393279,6.69547283 11.5259342,9.83829771 11.2285121,11.3633248 C11.1026617,12.008621 10.8548582,12.2249854 10.6149558,12.2461596 C10.0935924,12.2921758 9.69769267,11.9156852 9.19272668,11.5981993 C8.40255458,11.1013965 8.13911734,10.9180161 7.3721185,10.4332283 C6.48571864,9.87297217 6.85080034,9.6784879 7.35595703,9.17524981 C7.48815894,9.04355001 9.67825076,7.04590073 9.71077046,6.86250183 C9.7391276,6.70257812 9.7494847,6.68189389 9.67664063,6.60973958 C9.60379655,6.53758527 9.51674192,6.54658941 9.46083149,6.55876051 C9.38158015,6.57601267 8.17521836,7.33962686 5.84174612,8.84960308 C5.48344358,9.08558775 5.15890428,9.20056741 4.86812819,9.19454205 C4.54757089,9.18789957 3.93094724,9.02070014 3.47255094,8.87778221 C2.91030922,8.70248755 2.46345069,8.609808 2.50236203,8.31210343 C2.52262946,8.15704047 2.74526267,7.998458 3.17026167,7.83635602 Z";

    private const string CopySvg =
        """<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="8" y="8" width="12" height="12" rx="2.5"/><path d="M16 8V6a2 2 0 0 0-2-2H6a2 2 0 0 0-2 2v8a2 2 0 0 0 2 2h2"/></svg>""";

    private const string WnsSeal = "********************************";

    private const string BootScript =
        """<script>(function(){var d=document.documentElement;if(/CriOS\//.test(navigator.userAgent)&&/iPhone|iPod/.test(navigator.userAgent))d.classList.add("ios-chrome");var t=null;try{t=new URLSearchParams(location.search).get("theme")||localStorage.getItem("theme")}catch(e){}if(t)d.dataset.theme=t;try{history.scrollRestoration="manual"}catch(e){}if(!(window.matchMedia&&matchMedia("(prefers-reduced-motion: reduce)").matches)){d.classList.add("anim");setTimeout(function(){d.classList.remove("anim")},1500)}})();</script>""";

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

    public string RenderAuthPage(string redirectTo)
    {
        var cfg = options.CurrentValue;
        var safeRedirect = SanitizeRedirect(redirectTo);
        var brand = E(cfg.BrandName);
        var coreTitle = E(cfg.CoreTitle);
        var faqLogin = E(cfg.FaqLoginUrl);

        var body = $$"""
<main class="page narrow">
  <section class="auth">
    <div id="stage_phone">
      <svg class="hero-logo" viewBox="0 0 16 16" aria-hidden="true"><defs><linearGradient id="hero-grad-1" x1="50%" y1="0%" x2="50%" y2="100%"><stop stop-color="#38AEEB" offset="0%"/><stop stop-color="#279AD1" offset="100%"/></linearGradient></defs><circle fill="url(#hero-grad-1)" cx="8" cy="8" r="8"/><path fill="#FFFFFF" d="{{PlanePath}}"/></svg>
      <h1>Sign in to {{coreTitle}}</h1>
      <p>Manage your API apps or delete your account.<br>We’ll send a code via {{brand}}, not&nbsp;SMS.</p>

      <form class="card" id="my_send_form">
        <div class="field phone-field" id="phoneField">
          <div class="phone-group">
            <button type="button" class="country-btn" id="countryBtn" aria-haspopup="listbox" aria-expanded="false" aria-controls="countryPop">
              <span class="cflag" id="cFlag" aria-hidden="true"></span><span class="cname" id="cName">USA</span>
              <svg class="chev" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m7 10 5 5 5-5"/></svg>
            </button>
            <div class="country-search" id="countrySearch" inert>
              <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><circle cx="11" cy="11" r="6.5"/><path d="m16 16 4 4"/></svg>
              <input id="countryQ" type="text" placeholder="Search country or code" autocomplete="off" role="combobox" aria-expanded="false" aria-controls="countryList" aria-autocomplete="list" aria-label="Search country or code">
            </div>
            <div class="phone-row">
              <input id="my_login_code" class="dial-input" type="text" value="+1" inputmode="tel" autocomplete="off" aria-label="Country code">
              <span class="phone-sep" aria-hidden="true"></span>
              <div class="phone-num">
                <input id="my_login_phone" type="text" placeholder="Phone number" inputmode="tel" autocomplete="off" maxlength="20" aria-label="Phone number">
                <span class="ghost" id="phone_ghost" aria-hidden="true"><span class="ghost-typed"></span><span class="ghost-rest"></span></span>
              </div>
            </div>
            <div class="country-pop" id="countryPop" inert>
              <ul class="country-list" id="countryList" role="listbox" aria-label="Countries"></ul>
            </div>
          </div>
          <div class="hint"><span class="msg">The number you use in {{brand}}, in <a class="link" href="{{faqLogin}}" target="_blank" rel="noopener">international format</a></span></div>
        </div>
        <button class="btn primary block" type="submit">Next
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M5 12h14M13 6l6 6-6 6"/></svg></button>
        <div class="alert-slot inline" id="my_send_alert"></div>
      </form>
    </div>

    <div id="stage_code" class="my-hide">
      <svg class="hero-logo" viewBox="0 0 16 16" aria-hidden="true"><defs><linearGradient id="hero-grad-2" x1="50%" y1="0%" x2="50%" y2="100%"><stop stop-color="#38AEEB" offset="0%"/><stop stop-color="#279AD1" offset="100%"/></linearGradient></defs><circle fill="url(#hero-grad-2)" cx="8" cy="8" r="8"/><path fill="#FFFFFF" d="{{PlanePath}}"/></svg>
      <h1 id="my_code_phone"></h1>
      <p>We’ve sent a code via <b>{{brand}}</b> to your other device. <a class="link" href="/auth" id="my_wrong_number">Wrong number?</a></p>

      <form class="card" id="my_login_form" method="POST" action="/auth/login">
        <input type="hidden" id="my_login_phone_input" name="phone">
        <input type="hidden" id="my_random_hash" name="random_hash">
        <div class="field">
          <input id="my_password" type="text" name="password" class="code-input" placeholder=" " autocomplete="one-time-code" maxlength="20">
          <label for="my_password">Confirmation code</label>
          <div class="hint"><span class="msg">The code from the {{brand}} message</span></div>
        </div>
        <button class="btn primary block" type="submit">Sign in</button>
        <div class="alert-slot inline" id="my_code_alert"></div>
        <p class="resend">Didn’t get the code? <a id="my_resend_link" class="disabled"><span id="my_resend_text">Resend</span></a></p>
      </form>
    </div>
  </section>
</main>
""";

        var script =
            $"window.MyBrandName = {JsonSerializer.Serialize(cfg.BrandName)};\n" +
            $"var MyCountries = {PortalCountries.RawJson};\n" +
            $"var MyAuthRedirect = {JsonSerializer.Serialize(safeRedirect)};\n";

        return RenderLayout("Authorization", null, body, script);
    }

    public string RenderHomePage(PortalSession session)
    {
        var cfg = options.CurrentValue;
        var coreTitle = E(cfg.CoreTitle);

        var body = $$"""
<main class="home">
  <div class="home-head">
    <div class="home-title">
      <h1>Your {{coreTitle}}</h1>
      <p>Manage your API apps or delete your account.</p>
    </div>
  </div>
  <div class="home-card">
    <a href="/apps" class="opt-row opt-main">
      <span class="opt-text"><span class="opt-title">Development Tools</span><span class="opt-sub">Create and manage your API apps.</span></span>
      <span class="opt-art back" aria-hidden="true"><span class="art-bar"><i></i><i></i><i></i></span><span class="art-chat"><span class="art-feed"><i class="in" style="--w:46%"></i><i class="out" style="--w:38%"></i><i class="in" style="--w:62%"></i></span></span></span>
      <span class="opt-art front" aria-hidden="true"><span class="art-bar"><i></i><i></i><i></i></span><span class="art-code"><span class="art-lines"><b style="--w:38%"><em style="--w:30%"></em></b><b style="--w:62%;--x:1"></b><b style="--w:48%;--x:2"><em style="--w:45%"></em></b><b style="--w:70%;--x:2"></b><b style="--w:34%;--x:1"><em style="--w:55%"></em></b><b style="--w:56%;--x:1"></b><b style="--w:18%"></b></span></span></span>
    </a>
    <a href="/delete" class="opt-row opt-danger">
      <span class="opt-ico"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M4 7h16M10 11v6M14 11v6M6 7l1 12a2 2 0 0 0 2 2h6a2 2 0 0 0 2-2l1-12M9 7V4h6v3"/></svg></span>
      <span class="opt-text"><span class="opt-title">Delete account</span><span class="opt-sub">Permanently remove your account.</span></span>
    </a>
    <a href="/auth/logout" class="opt-row">
      <span class="opt-ico"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M15 4h3a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-3M10 17l5-5-5-5M15 12H3"/></svg></span>
      <span class="opt-text"><span class="opt-title">Log out</span><span class="opt-sub">Sign out on this device.</span></span>
    </a>
  </div>
</main>
""";

        return RenderLayout(cfg.CoreTitle, session, body, string.Empty);
    }

    public string RenderCreateAppPage(PortalSession session)
    {
        var cfg = options.CurrentValue;
        var brand = E(cfg.BrandName);
        var termsUrl = E(cfg.TermsUrl);

        var body = $$"""
<main class="page">
  {{RenderSidebar("apps")}}
  {{RenderMobileBack("/", cfg.CoreTitle)}}
  <section>
    <div class="head">
      <h1>Create new application</h1>
      <p>Register an app to get an <b>api_id</b> and <b>api_hash</b> for the {{brand}} API. You can change the title and short name later.</p>
    </div>

    <form class="card" id="app_create_form">
      <input type="hidden" name="hash" value="{{E(session.CsrfHash)}}"/>

      <h2>About the app</h2>
      <p class="sub">Shown to you only. Avoid the word “Telegram” in the title and short name.</p>

      <div class="grid2">
        <div class="field">
          <input id="app_title" name="app_title" type="text" placeholder=" " maxlength="255" autocomplete="off">
          <label for="app_title">App title</label>
          <div class="hint"><span class="msg">At least 5 characters</span><span class="count"></span></div>
        </div>
        <div class="field">
          <input id="app_shortname" name="app_shortname" type="text" placeholder=" " maxlength="32" autocomplete="off">
          <label for="app_shortname">Short name</label>
          <div class="hint"><span class="msg">alphanumeric, 5-32 characters</span><span class="count"></span></div>
        </div>
      </div>

      <div class="field">
        <input id="app_url" name="app_url" type="text" placeholder=" " autocomplete="off">
        <label for="app_url">URL</label>
        <div class="hint"><span class="msg">Optional. Full address with https://</span></div>
      </div>

      <div class="label-row">Platform</div>
      <div class="platforms">
        <label class="chip on"><input type="radio" name="app_platform" value="android" checked>{{PlatformSvg("android")}}Android</label>
        <label class="chip"><input type="radio" name="app_platform" value="ios">{{PlatformSvg("ios")}}iOS</label>
        <label class="chip"><input type="radio" name="app_platform" value="desktop">{{PlatformSvg("desktop")}}Desktop</label>
        <label class="chip"><input type="radio" name="app_platform" value="web">{{PlatformSvg("web")}}Web</label>
        <label class="chip"><input type="radio" name="app_platform" value="bot">{{PlatformSvg("bot")}}Bot / Server</label>
        <label class="chip"><input type="radio" name="app_platform" value="other">{{PlatformSvg("other")}}Other (specify in description)</label>
      </div>

      <div class="field">
        <textarea id="app_desc" name="app_desc" placeholder=" " maxlength="512" rows="3"></textarea>
        <label for="app_desc">Description</label>
        <div class="hint count-hint"><span class="msg"></span><span class="count"></span></div>
      </div>

      <div class="card-bar">
        <div class="alert-slot inline" id="app_form_alert"></div>
        <span class="legal">By creating an app you accept the <a href="{{termsUrl}}" target="_blank" rel="noopener">API Terms of Service</a>.</span>
        <button type="submit" class="btn primary" id="app_create_btn" disabled><span>Create<span class="full-label"> application</span></span></button>
      </div>
    </form>
  </section>
</main>
""";

        return RenderLayout("Create new application", session, body, string.Empty);
    }

    public string RenderAppConfigPage(PortalSession session, PortalAppRecord app, string credsJson, string publicKeyPem)
    {
        var cfg = options.CurrentValue;
        var brand = E(cfg.BrandName);
        var createdStr = DateTimeOffset.FromUnixTimeSeconds(app.CreatedAt)
            .UtcDateTime
            .ToString("d MMM yyyy", CultureInfo.InvariantCulture);

        var urlFieldHtml = string.IsNullOrWhiteSpace(app.Url)
            ? string.Empty
            : $$"""
        <div class="field ro">
          <input id="app_url" type="text" placeholder=" " value="{{E(app.Url)}}" readonly tabindex="-1">
          <label for="app_url">URL</label>
          <button type="button" class="icon-btn" title="Copy" data-copy="{{E(app.Url)}}">{{CopySvg}}</button>
        </div>
""";

        var serversBuilder = new StringBuilder();
        var serverList = cfg.MtprotoServers is { Count: > 0 }
            ? cfg.MtprotoServers
            : [new MtprotoServerOption { Name = "Production configuration", Address = "5.231.230.95:20443", DcLabel = "DC 2", Protocol = "MTProto 2.0", OpenByDefault = true }];

        foreach (var srv in serverList)
        {
            var pem = !string.IsNullOrWhiteSpace(srv.PublicKeyPem) ? srv.PublicKeyPem.Trim() : publicKeyPem.Trim();
            var pemAttr = E(pem).Replace("\r\n", "\n").Replace("\n", "&#10;");
            var openAttr = srv.OpenByDefault ? " open" : string.Empty;
            serversBuilder.AppendLine($$"""
        <details class="server"{{openAttr}}>
          <summary><span class="n">{{E(srv.Name)}}</span><span class="a"><span class="av">{{E(srv.Address)}}</span><span class="icon-btns"><button type="button" class="icon-btn" title="Copy" aria-label="Copy address" data-copy="{{E(srv.Address)}}">{{CopySvg}}</button></span></span><span class="dc">{{E(srv.DcLabel)}}</span><span class="p">{{E(srv.Protocol)}}</span><span class="t">Public keys</span></summary>
          <div class="key"><pre>{{E(pem)}}</pre><span class="icon-btns"><button type="button" class="icon-btn" title="Copy" data-copy="{{pemAttr}}">{{CopySvg}}</button></span></div>
        </details>
""");
        }

        var body = $$"""
<main class="page">
  {{RenderSidebar("apps")}}
  {{RenderMobileBack("/", cfg.CoreTitle)}}
  <section>
    <form id="fcm_delete_form" method="POST" action="/apps/fcm_service_account_delete">
      <input type="hidden" name="hash" value="{{E(session.CsrfHash)}}"/>
    </form>
    <form id="wns_delete_form" method="POST" action="/apps/wns_cred_delete">
      <input type="hidden" name="hash" value="{{E(session.CsrfHash)}}"/>
    </form>

    <div class="head">
      <h1>{{E(app.Title)}}</h1>
      <p class="app-meta">{{PlatformSvg(app.Platform)}}{{E(PlatformDisplayName(app.Platform))}} · created {{E(createdStr)}}.</p>
    </div>

    <div class="card">
      <h2>Credentials</h2>
      <p class="sub">Create your own {{brand}} client, connected to the same cloud as the official apps. Copy your <b>api_id</b> and <b>api_hash</b> below.</p>
      <div class="warn-rows creds-note">
        <div class="warn-row">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="12" cy="12" r="9"/><path d="M12 11v5M12 7.5v.01"/></svg>
          <div class="t"><b>Keep your api_hash private</b>Anyone who has it can use your app’s quota. One api_id per account.</div>
        </div>
        <div class="warn-row">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M4 5.5A1.5 1.5 0 0 1 5.5 4H10a2 2 0 0 1 2 2v14a1.5 1.5 0 0 0-1.5-1.5h-5A1.5 1.5 0 0 1 4 17Z"/><path d="M20 5.5A1.5 1.5 0 0 0 18.5 4H14a2 2 0 0 0-2 2v14a1.5 1.5 0 0 1 1.5-1.5h5A1.5 1.5 0 0 0 20 17Z"/></svg>
          <div class="t"><b>What are api_id and api_hash?</b>How they work and how to use them in your app.</div>
          <a class="link go" href="{{E(cfg.ObtainingApiIdUrl)}}" target="_blank" rel="noopener">Learn more →</a>
        </div>
      </div>
      <div class="creds">
        <div class="cred">
          <div class="k">App api_id</div>
          <div class="v"><span class="vv">{{app.ApiId}}</span>
            <span class="icon-btns"><button type="button" class="icon-btn" title="Copy" data-copy="{{app.ApiId}}">{{CopySvg}}</button></span>
          </div>
        </div>
        <div class="cred">
          <div class="k">App api_hash</div>
          <div class="v masked spoiler" id="api_hash_value" data-value="{{E(app.ApiHash)}}"><span class="vv">••••••••••••••••••••••••••••••••</span>
            <span class="icon-btns">
              <button type="button" class="icon-btn" title="Show" data-reveal="#api_hash_value"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><defs><mask id="eye-cut" maskUnits="userSpaceOnUse" x="0" y="0" width="24" height="24"><rect width="24" height="24" fill="#fff" stroke="none"/><path class="eye-gap" pathLength="1" d="M4 4l16 16" stroke="#000" stroke-width="5"/></mask></defs><g mask="url(#eye-cut)"><path d="M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12Z"/><circle cx="12" cy="12" r="3"/></g><path class="eye-slash" pathLength="1" d="M4 4l16 16"/></svg></button>
              <button type="button" class="icon-btn" title="Copy" data-copy="{{E(app.ApiHash)}}">{{CopySvg}}</button>
            </span>
          </div>
        </div>
      </div>
    </div>

    <form class="card" id="app_edit_form">
      <input type="hidden" name="hash" value="{{E(session.CsrfHash)}}"/>
      <h2>App configuration</h2>
      <p class="sub">Only the title and short name can be changed.</p>
      <div class="alert-slot" id="app_form_alert"></div>
      <div class="grid2">
        <div class="field">
          <input id="app_title" name="app_title" type="text" placeholder=" " maxlength="255" value="{{E(app.Title)}}" autocomplete="off">
          <label for="app_title">App title</label>
          <div class="hint"><span class="msg">At least 5 characters</span></div>
        </div>
        <div class="field">
          <input id="app_shortname" name="app_shortname" type="text" placeholder=" " maxlength="32" value="{{E(app.ShortName)}}" autocomplete="off">
          <label for="app_shortname">Short name</label>
          <div class="hint"><span class="msg">alphanumeric, 5-32 characters</span></div>
        </div>
        {{urlFieldHtml}}
      </div>
      <div class="card-bar">
        <div class="card-bar-inner">
          <button type="button" class="btn ghost soft-hidden" id="app_cancel_btn">Cancel</button>
          <button type="submit" class="btn primary" id="app_save_btn">Save changes</button>
        </div>
      </div>
    </form>

    <div class="card">
      <h2>Push credentials</h2>
      <p class="sub">Used to deliver push notifications to your app.</p>
      <div class="push-tiles">
        <div class="cred">
          <div class="k">FCM</div>
          <div class="pv"><span class="pv-l">FCM service account</span><span class="actions-inline"><a class="link" href="/apps/fcm_service_account">Update</a><a href="#" class="link-danger" style="display: none;" onclick="if (confirm('Are you sure to delete credentials?')) {document.getElementById('fcm_delete_form').submit();} return false;">Delete</a></span></div>
        </div>
        <div class="cred">
          <div class="k">WNS</div>
          <div class="pv"><span class="pv-l">WNS package SID</span><span class="actions-inline"><a class="link" href="/apps/wns_cred">Update</a><a href="#" class="link-danger" style="display: none;" onclick="if (confirm('Are you sure to delete credentials?')) {document.getElementById('wns_delete_form').submit();} return false;">Delete</a></span></div>
        </div>
      </div>
    </div>

    <div class="card">
      <h2>Available MTProto servers</h2>
      <p class="sub">Connect to the {{brand}} MTProto server using the address and RSA public key below.</p>
      <div class="warn-rows creds-note servers-note">
        <div class="warn-row">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="3.5" y="3" width="17" height="18" rx="3"/><path d="M3.5 9h17M3.5 15h17"/><circle cx="7.5" cy="6" r=".95" fill="currentColor" stroke="none"/><circle cx="7.5" cy="12" r=".95" fill="currentColor" stroke="none"/><circle cx="7.5" cy="18" r=".95" fill="currentColor" stroke="none"/><path d="M11.5 6h5M11.5 12h5M11.5 18h5"/></svg>
          <div class="t"><b>Working with data centers</b>How to choose a DC, handle redirects and move between DCs.</div>
          <a class="link go" href="{{E(cfg.DatacenterUrl)}}" target="_blank" rel="noopener">Learn more →</a>
        </div>
      </div>
      <div class="servers">
{{serversBuilder}}
      </div>
    </div>

    <div class="card resources">
      <h2>Resources</h2>
      <div class="warn-rows resources-list">
        <div class="warn-row">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M4 5.5A1.5 1.5 0 0 1 5.5 4H10a2 2 0 0 1 2 2v14a1.5 1.5 0 0 0-1.5-1.5h-5A1.5 1.5 0 0 1 4 17Z"/><path d="M20 5.5A1.5 1.5 0 0 0 18.5 4H14a2 2 0 0 0-2 2v14a1.5 1.5 0 0 1 1.5-1.5h5A1.5 1.5 0 0 0 20 17Z"/></svg>
          <div class="t"><b>Getting started</b>Learn how to build apps with the {{brand}} API.</div>
          <a class="link go" href="{{E(cfg.DocsUrl)}}" target="_blank" rel="noopener">Learn more →</a>
        </div>
        <div class="warn-row">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m8 8-4 4 4 4M16 8l4 4-4 4"/></svg>
          <div class="t"><b>TDLib</b>The ready-made library for building {{brand}} clients.</div>
          <a class="link go" href="{{E(cfg.TdlibUrl)}}" target="_blank" rel="noopener">Learn more →</a>
        </div>
        <div class="warn-row">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8Z"/><path d="M14 3v5h5M9 13h6M9 17h4"/></svg>
          <div class="t"><b>API Terms of Service</b>Read the rules for using the {{brand}} API.</div>
          <a class="link go" href="{{E(cfg.TermsUrl)}}" target="_blank" rel="noopener">Read →</a>
        </div>
      </div>
    </div>
  </section>
</main>
""";

        return RenderLayout("App configuration", session, body, $"window.MyCreds = {credsJson};\n");
    }

    public string RenderFcmPage(PortalSession session, string credsJson)
    {
        var cfg = options.CurrentValue;
        var brand = E(cfg.BrandName);

        var body = $$"""
<main class="page">
  {{RenderSidebar("apps")}}
  {{RenderMobileBack("/apps", "Development Tools")}}
  <section>
    <div class="head">
      <h1>FCM credentials</h1>
      <p>Lets {{brand}} send push notifications to your Android app.</p>
    </div>

    <form class="card" enctype="multipart/form-data" method="POST" id="fcm_form" action="/apps/fcm_service_account">
      <input type="hidden" name="hash" value="{{E(session.CsrfHash)}}"/>

      <h2>Firebase Cloud Messaging</h2>
      <p class="sub">Upload the service account key from the Firebase console, under Project settings → Service accounts.</p>

      <div class="drop" id="fcm_drop">
        <input id="fcm_service_json" name="fcm_service_json" type="file" accept=".json,application/json">
        <label class="drop-empty" for="fcm_service_json">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8Z"/><path d="M14 3v5h5M12 17v-6M9.5 13.5 12 11l2.5 2.5"/></svg>
          <span class="drop-t">Drop the JSON key here or <span class="link">choose a file</span></span>
        </label>
        <div class="drop-file" hidden>
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M8 3H7a2 2 0 0 0-2 2v5a2 2 0 0 1-2 2 2 2 0 0 1 2 2v5a2 2 0 0 0 2 2h1M16 21h1a2 2 0 0 0 2-2v-5a2 2 0 0 1 2-2 2 2 0 0 1-2-2V5a2 2 0 0 0-2-2h-1"/></svg>
          <span class="drop-meta"><span class="drop-name"></span><span class="drop-sub"></span></span>
          <label class="link drop-replace" for="fcm_service_json" hidden>Replace</label>
        </div>
      </div>
      <div class="drop-hint"><span class="msg">A .json file with "type": "service_account"</span></div>

      <div class="card-bar">
        <a class="link help" href="https://firebase.google.com/docs/cloud-messaging/auth-server#provide-credentials-manually" target="_blank" rel="noopener">How do I get this?</a>
        <div class="fcm-actions">
          <button type="button" class="btn danger fcm-delete" id="fcm_delete_btn" hidden disabled>Delete</button>
          <button type="submit" class="btn primary" id="fcm_save_btn" disabled>Update</button>
        </div>
      </div>
    </form>
  </section>
</main>
""";

        return RenderLayout("App configuration", session, body, $"window.MyCreds = {credsJson};\n");
    }

    public string RenderWnsPage(PortalSession session, PortalAppRecord app, string credsJson)
    {
        var cfg = options.CurrentValue;
        var brand = E(cfg.BrandName);
        var sidValue = E(app.Wns?.Sid ?? string.Empty);
        var hasWns = app.Wns != null;
        var secretAttr = hasWns ? $" data-sealed=\"\" value=\"{WnsSeal}\"" : " value=\"\"";

        var body = $$"""
<main class="page">
  {{RenderSidebar("apps")}}
  {{RenderMobileBack("/apps", "Development Tools")}}
  <section>
    <div class="head">
      <h1>WNS credentials</h1>
      <p>Lets {{brand}} send push notifications to your Windows app.</p>
    </div>

    <form class="card" method="POST" id="wns_form" action="/apps/wns_cred">
      <input type="hidden" name="hash" value="{{E(session.CsrfHash)}}"/>

      <h2>Windows Notification Service</h2>
      <p class="sub">Both values are in Partner Center, under your app’s Product identity.</p>
      <div class="alert-slot" id="wns_alert"></div>

      <div class="field">
        <input id="wns_package_sid" name="wns_package_sid" type="text" placeholder=" " autocomplete="off" spellcheck="false" value="{{sidValue}}">
        <label for="wns_package_sid">WNS package SID</label>
        <div class="hint"><span class="msg">Starts with ms-app://S-1-15-2-</span></div>
      </div>

      <div class="field secret">
        <input id="wns_client_secret" name="wns_client_secret" type="password" placeholder=" " autocomplete="off" spellcheck="false" data-seal="{{WnsSeal}}"{{secretAttr}}>
        <label for="wns_client_secret">WNS client secret</label>
        <button type="button" class="icon-btn eye" title="Show" data-reveal><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><defs><mask id="eye-cut-wns" maskUnits="userSpaceOnUse" x="0" y="0" width="24" height="24"><rect width="24" height="24" fill="#fff" stroke="none"/><path class="eye-gap" pathLength="1" d="M4 4l16 16" stroke="#000" stroke-width="5"/></mask></defs><g mask="url(#eye-cut-wns)"><path d="M2.5 12S6 5.5 12 5.5 21.5 12 21.5 12 18 18.5 12 18.5 2.5 12 2.5 12Z"/><circle cx="12" cy="12" r="3"/></g><path class="eye-slash" pathLength="1" d="M4 4l16 16"/></svg></button>
        <div class="hint"><span class="msg">Keep it private</span></div>
      </div>

      <div class="card-bar">
        <a class="link help" href="https://learn.microsoft.com/en-us/windows/apps/design/shell/tiles-and-notifications/windows-push-notification-services--wns--overview" target="_blank" rel="noopener">Where do I find these?</a>
        <div class="wns-actions">
          <button type="button" class="btn danger wns-delete" id="wns_delete_btn" hidden disabled>Delete</button>
          <button type="submit" class="btn primary" id="wns_save_btn" disabled>Update</button>
        </div>
      </div>
    </form>
  </section>
</main>
""";

        return RenderLayout("App configuration", session, body, $"window.MyCreds = {credsJson};\n");
    }

    public string RenderDeletePage(PortalSession session)
    {
        var cfg = options.CurrentValue;
        var brand = E(cfg.BrandName);

        var body = $$"""
<main class="page">
  {{RenderSidebar("delete")}}
  {{RenderMobileBack("/", cfg.CoreTitle)}}
  <section>
    <div class="head" id="deactivate_head">
      <h1>Delete Your Account?</h1>
      <p>If you delete your account, all your messages and contacts will be deleted beyond retrieval. All groups and channels that you've created will be orphaned and left without a creator (but admins will retain their rights).</p>
    </div>

    <div id="deactivate_result_wrap" class="my-hide">
      <svg class="done-ico" viewBox="0 0 16 16" aria-hidden="true"><circle cx="8" cy="8" r="8" fill="currentColor"/><path class="done-plane" d="{{PlanePath}}"/></svg>
      <div class="head">
        <h1>Your account was successfully deleted from our system.</h1>
        <p>Come back soon.</p>
      </div>
      <div class="result-actions"><a class="btn primary" href="/auth">Sign in again</a></div>
    </div>

    <form class="card" id="deactivate_phone_form">
      <input type="hidden" name="hash" value="{{E(session.CsrfHash)}}"/>

      <div class="warn-rows">
        <div class="warn-row main">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/></svg>
          <div class="t"><b>You may not be able to sign up again for several days</b>Only delete your account if you no longer want to use {{brand}}.</div>
        </div>
        <div class="warn-row">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="6" y="2.5" width="12" height="19" rx="2.5"/><path d="M11 18h2"/></svg>
          <div class="t"><b>Just changing your number?</b>You can do it in {{brand}} without deleting the account.</div>
          <a class="link go" href="{{E(cfg.FaqChangePhoneUrl)}}" target="_blank" rel="noopener">Change number →</a>
        </div>
        <div class="warn-row">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3 4.5 6v5.5c0 4.6 3.2 8.3 7.5 9.5 4.3-1.2 7.5-4.9 7.5-9.5V6L12 3Z"/><path d="m9.5 9.5 5 5M14.5 9.5l-5 5"/></svg>
          <div class="t"><b>Spam limits stay</b>Deleting the account does not remove limitations for spam.</div>
          <a class="link go" href="{{E(cfg.FaqSpamUrl)}}" target="_blank" rel="noopener">Learn more →</a>
        </div>
      </div>

      <div class="cred ro-field">
        <div class="k">Your phone number</div>
        <div class="v"><span class="vv" id="account_phone">{{E(session.RawPhone)}}</span>
          <span class="icon-btns"><button type="button" class="icon-btn" title="Copy" data-copy="{{E(session.RawPhone)}}">{{CopySvg}}</button></span>
        </div>
      </div>

      <div class="field">
        <textarea id="deactivate_message" placeholder=" " maxlength="512" rows="3"></textarea>
        <label for="deactivate_message">Why are you leaving?</label>
        <div class="hint count-hint"><span class="msg"></span><span class="count" id="deactivate_message_count"></span></div>
      </div>

      <div class="actions" id="deactivate_actions">
        <button type="submit" class="btn danger">Delete My Account</button>
      </div>

      <div class="confirm-box" id="deactivate_confirm_box" inert><div class="confirm-inner">
        <p class="warn-text"><b>Are you sure?</b><br>Enter the phone number linked to this account to confirm. This cannot be undone.</p>
        <div class="field">
          <input id="deactivate_phone_confirm" type="tel" inputmode="tel" placeholder=" " autocomplete="off">
          <label for="deactivate_phone_confirm">Phone number</label>
          <span class="ghost" id="deactivate_phone_ghost" aria-hidden="true"><span class="ghost-typed"></span><span class="ghost-rest"></span></span>
          <div class="hint"><span class="msg" id="deactivate_phone_hint"></span></div>
        </div>
        <div class="alert-slot" id="deactivate_code_alert"></div>
        <div class="actions">
          <button type="button" class="btn secondary" id="deactivate_cancel_btn">Cancel</button>
          <button type="button" class="btn danger" id="deactivate_confirm_btn" disabled><span>Yes, delete<span class="full-label"> my account</span></span></button>
        </div>
      </div></div>

    </form>
  </section>
</main>
""";

        var script = $"var MyCountries = {PortalCountries.RawJson};\n";
        return RenderLayout($"Delete {cfg.BrandName} Account", session, body, script);
    }

    private string RenderLayout(string title, PortalSession? session, string mainHtml, string inlineScript)
    {
        var cfg = options.CurrentValue;
        var accountRow = session == null
            ? string.Empty
            : $"""<div class="sm-account"><div class="avatar{(session.Initials.Length > 1 ? " two" : "")}">{E(session.Initials)}</div><span class="sm-phone">{E(session.RawPhone)}</span></div>""";
        var logoutRow = session == null
            ? string.Empty
            : """<a class="sm-logout" href="/auth/logout"><svg viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M9 4H6a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h3M15 17l5-5-5-5M20 12H9"/></svg><span>Log out</span></a>""";

        return $$"""
<!DOCTYPE html>
<html>
  <head>
    <meta charset="utf-8">
    <title>{{E(title)}}</title>
    <meta name="viewport" content="width=device-width, initial-scale=1.0, interactive-widget=resizes-content">
    <link rel="icon" type="image/svg+xml" href="/img/website_icon.svg?4">
    <link rel="apple-touch-icon" sizes="180x180" href="/img/apple-touch-icon.png">
    <link rel="icon" type="image/png" sizes="32x32" href="/img/favicon-32x32.png">
    <link rel="icon" type="image/png" sizes="16x16" href="/img/favicon-16x16.png">
    <link rel="alternate icon" href="/img/favicon.ico" type="image/x-icon" />
    {{BootScript}}
    <link href="/css/my-telegram.css?19" rel="stylesheet">
    <script src="/js/browser-theme.js?1"></script>
  </head>
  <body>
    <header class="topbar">
    <div class="topbar-inner">
      <a class="brand" href="/"><svg class="brand-logo" viewBox="0 0 16 16" aria-hidden="true"><defs><linearGradient id="tg-logo-grad" x1="50%" y1="0%" x2="50%" y2="100%"><stop stop-color="#38AEEB" offset="0%"/><stop stop-color="#279AD1" offset="100%"/></linearGradient><clipPath id="tg-logo-clip"><circle cx="8" cy="8" r="8"/></clipPath></defs><circle class="logo-disc" fill="url(#tg-logo-grad)" cx="8" cy="8" r="8"/><g clip-path="url(#tg-logo-clip)"><g class="logo-plane"><path fill="#FFFFFF" d="{{PlanePath}}"/></g></g></svg>{{E(cfg.CoreTitle)}}</a>
      <div class="spacer"></div>
      <nav class="header-links"><a href="{{E(cfg.DocsUrl)}}" target="_blank" rel="noopener">Getting started</a><a href="{{E(cfg.TdlibUrl)}}" target="_blank" rel="noopener">TDLib</a><a href="{{E(cfg.TermsUrl)}}" target="_blank" rel="noopener">API Terms</a></nav>
      <div class="settings">
        <button class="gear-btn" type="button" aria-label="Settings" aria-expanded="false"><svg viewBox="0 0 24 24" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M18.15 9.61L21.05 9.88L21.05 14.12L18.15 14.39L17.15 16.13L18.37 18.78L14.69 20.90L13.01 18.52L10.99 18.52L9.31 20.90L5.63 18.78L6.85 16.13L5.85 14.39L2.95 14.12L2.95 9.88L5.85 9.61L6.85 7.87L5.63 5.22L9.31 3.10L10.99 5.48L13.01 5.48L14.69 3.10L18.37 5.22L17.15 7.87Z"/><circle cx="12" cy="12" r="2.6"/></svg></button>
        <div class="settings-menu" inert>
          {{accountRow}}
          <div class="sm-theme"><span class="sm-label">Theme</span><div class="theme-seg" role="radiogroup" aria-label="Theme"><button type="button" role="radio" aria-checked="false" data-theme-set="light" aria-label="Light" title="Light"><span class="ti ti-sun" aria-hidden="true"></span></button><button type="button" role="radio" aria-checked="false" data-theme-set="dark" aria-label="Dark" title="Dark"><span class="ti ti-moon" aria-hidden="true"></span></button><button type="button" role="radio" aria-checked="false" data-theme-set="system" aria-label="System" title="System"><svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="8" fill="none" stroke="currentColor" stroke-width="1.8"/><path d="M12 4a8 8 0 0 0 0 16Z" fill="currentColor"/></svg></button></div></div>
          {{logoutRow}}
        </div>
      </div>
    </div>
    </header>
{{mainHtml}}
    <script src="/js/my-telegram.js?14"></script>
    <script>{{inlineScript}}</script>
  </body>
</html>
""";
    }

    private static string RenderSidebar(string active) => $$"""
<aside class="side">
  <a class="{{(active == "apps" ? "active" : "")}}" href="/apps" title="Development Tools"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="m8 8-4 4 4 4M16 8l4 4-4 4M13.5 5l-3 14"/></svg><span class="label">Development Tools</span></a>
  <hr>
  <a class="danger{{(active == "delete" ? " active" : "")}}" href="/delete" title="Delete account"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M4 7h16M10 11v6M14 11v6M6 7l1 12a2 2 0 0 0 2 2h6a2 2 0 0 0 2-2l1-12M9 7V4h6v3"/></svg><span class="label">Delete account</span></a>
</aside>
""";

    private static string RenderMobileBack(string href, string label) =>
        $"""<a class="mob-back" href="{E(href)}"><svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m15 18-6-6 6-6"/></svg>{E(label)}</a>""";

    private static string PlatformDisplayName(string platform) => platform.ToLowerInvariant() switch
    {
        "android" => "Android",
        "ios" => "iOS",
        "desktop" => "Desktop",
        "web" => "Web",
        "bot" => "Bot / Server",
        _ => "Other"
    };

    private static string PlatformSvg(string platform) => platform.ToLowerInvariant() switch
    {
        "android" => """<svg aria-hidden="true" viewBox="0 0 24 24" fill="currentColor"><path d="M2.5 18.5a9.5 9.5 0 0 1 19 0Z"/><path d="m6.6 6.4 2 3M17.4 6.4l-2 3" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"/><circle cx="8.3" cy="14.6" r="1.15" fill="var(--chip-eye)"/><circle cx="15.7" cy="14.6" r="1.15" fill="var(--chip-eye)"/></svg>""",
        "ios" => """<svg aria-hidden="true" viewBox="0 0 24 24" fill="currentColor"><path d="M16.4 12.6c0-2.5 2-3.7 2.1-3.8a4.6 4.6 0 0 0-3.6-2c-1.5-.2-3 .9-3.7.9-.8 0-2-.9-3.2-.9a4.8 4.8 0 0 0-4 2.5c-1.8 3-.5 7.5 1.2 10 .8 1.2 1.8 2.6 3.1 2.5 1.3 0 1.7-.8 3.2-.8s1.9.8 3.2.8c1.3 0 2.2-1.2 3-2.4a10 10 0 0 0 1.3-2.8 4.4 4.4 0 0 1-2.6-4ZM14 5.2A4.3 4.3 0 0 0 15 2a4.4 4.4 0 0 0-2.9 1.5 4.1 4.1 0 0 0-1 3.1A3.7 3.7 0 0 0 14 5.2Z"/></svg>""",
        "desktop" => """<svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="18" height="13" rx="2"/><path d="M8 21h8M12 17v4"/></svg>""",
        "web" => """<svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3c2.5 2.8 3.5 5.8 3.5 9s-1 6.2-3.5 9c-2.5-2.8-3.5-5.8-3.5-9s1-6.2 3.5-9Z"/></svg>""",
        "bot" => """<svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4.5" width="18" height="15" rx="2.5"/><path d="m7.5 10 2.5 2.5L7.5 15M12.5 15h4"/></svg>""",
        _ => """<svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"><circle cx="6" cy="12" r="1.3"/><circle cx="12" cy="12" r="1.3"/><circle cx="18" cy="12" r="1.3"/></svg>"""
    };

    public static string SanitizeRedirect(string? to) => (to ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "apps" or "/apps" => "/apps",
        "delete" or "/delete" => "/delete",
        "deactivate" or "/deactivate" => "/deactivate",
        "fcm" or "/apps/fcm_service_account" => "/apps/fcm_service_account",
        "wns" or "/apps/wns_cred" => "/apps/wns_cred",
        _ => "/"
    };
}
