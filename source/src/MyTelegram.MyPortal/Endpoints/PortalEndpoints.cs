using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using MyTelegram.MyPortal.Services;
using MyTelegram.MyPortal.Views;

namespace MyTelegram.MyPortal.Endpoints;

public static class PortalEndpoints
{
    public static void MapPortalEndpoints(this WebApplication app)
    {
        app.MapGet("/healthz", () => Results.Ok(new { ok = true }));

        app.MapGet("/", async (HttpContext ctx, IPortalAuthService auth, PortalHtmlRenderer html, IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Redirect("/auth");
            }

            return Results.Content(html.RenderHomePage(session), "text/html; charset=utf-8");
        });

        app.MapGet("/auth", async (HttpContext ctx, IPortalAuthService auth, PortalHtmlRenderer html, IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var target = PortalHtmlRenderer.SanitizeRedirect(ctx.Request.Query["to"]);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session != null)
            {
                return Results.Redirect(target);
            }

            return Results.Content(html.RenderAuthPage(target), "text/html; charset=utf-8");
        });

        app.MapPost("/auth/send_password", async (HttpContext ctx, IPortalAuthService auth) =>
        {
            SetNoStore(ctx);
            var form = await ReadFormSafeAsync(ctx);
            var phone = form?["phone"].ToString();
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var preferredLang = ExtractPreferredLang(ctx);

            var result = await auth.SendLoginCodeAsync(phone, ip, preferredLang, ctx.RequestAborted);
            if (!result.Ok)
            {
                return Results.Json(new { text = result.ErrorText }, statusCode: result.StatusCode);
            }

            return Results.Json(new { random_hash = result.RandomHash });
        });

        app.MapPost("/auth/login", async (HttpContext ctx, IPortalAuthService auth, IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var form = await ReadFormSafeAsync(ctx);
            var phone = form?["phone"].ToString();
            var randomHash = form?["random_hash"].ToString();
            var password = form?["password"].ToString();

            var result = await auth.VerifyLoginCodeAsync(phone, randomHash, password, ctx.RequestAborted);
            if (!result.Ok || result.Session == null)
            {
                return Results.Json(
                    result.ErrorField != null
                        ? new { text = result.ErrorText, field = result.ErrorField }
                        : (object)new { text = result.ErrorText },
                    statusCode: result.StatusCode);
            }

            var cfg = opts.CurrentValue;
            ctx.Response.Cookies.Append(cfg.SessionCookieName, result.Session.Token, new CookieOptions
            {
                HttpOnly = true,
                Secure = cfg.SecureCookies && ctx.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                Expires = DateTimeOffset.UtcNow.AddDays(Math.Max(1, cfg.SessionTtlDays))
            });

            return Results.Content("true", "application/json; charset=utf-8");
        });

        app.MapMethods("/auth/logout", ["GET", "POST"], async (HttpContext ctx, IPortalAuthService auth, IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var cfg = opts.CurrentValue;
            if (ctx.Request.Cookies.TryGetValue(cfg.SessionCookieName, out var token))
            {
                await auth.RevokeSessionAsync(token, ctx.RequestAborted);
            }

            ClearSessionCookie(ctx, cfg);
            return Results.Redirect("/auth");
        });

        app.MapGet("/apps", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            PortalHtmlRenderer html,
            IPublicKeyProvider publicKeyProvider,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Redirect("/auth?to=apps");
            }

            var appRecord = await apps.GetByOwnerUserIdAsync(session.UserId, ctx.RequestAborted);
            if (appRecord == null)
            {
                return Results.Content(html.RenderCreateAppPage(session), "text/html; charset=utf-8");
            }

            var credsJson = SerializeCreds(appRecord);
            var pem = publicKeyProvider.GetPublicKeyPem();
            return Results.Content(html.RenderAppConfigPage(session, appRecord, credsJson, pem), "text/html; charset=utf-8");
        });

        app.MapPost("/apps/create", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Json(new { text = "Authorization required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var form = await ReadFormSafeAsync(ctx);
            if (!VerifyCsrf(session, form?["hash"].ToString()))
            {
                return Results.Json(new { text = "Invalid form token. Please reload the page." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var result = await apps.CreateAsync(
                session.UserId,
                form?["app_title"].ToString(),
                form?["app_shortname"].ToString(),
                form?["app_url"].ToString(),
                form?["app_platform"].ToString(),
                form?["app_desc"].ToString(),
                ctx.RequestAborted);

            if (!result.Ok)
            {
                return Results.Json(
                    result.ErrorField != null
                        ? new { text = result.ErrorText, field = result.ErrorField }
                        : (object)new { text = result.ErrorText },
                    statusCode: result.StatusCode);
            }

            return Results.Content("true", "application/json; charset=utf-8");
        });

        app.MapPost("/apps/save", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Json(new { text = "Authorization required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var form = await ReadFormSafeAsync(ctx);
            if (!VerifyCsrf(session, form?["hash"].ToString()))
            {
                return Results.Json(new { text = "Invalid form token. Please reload the page." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var result = await apps.UpdateAsync(
                session.UserId,
                form?["app_title"].ToString(),
                form?["app_shortname"].ToString(),
                ctx.RequestAborted);

            if (!result.Ok)
            {
                return Results.Json(
                    result.ErrorField != null
                        ? new { text = result.ErrorText, field = result.ErrorField }
                        : (object)new { text = result.ErrorText },
                    statusCode: result.StatusCode);
            }

            return Results.Content("true", "application/json; charset=utf-8");
        });

        app.MapGet("/apps/creds", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Json(new { text = "Authorization required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var appRecord = await apps.GetByOwnerUserIdAsync(session.UserId, ctx.RequestAborted);
            return Results.Content(SerializeCreds(appRecord), "application/json; charset=utf-8");
        });

        app.MapGet("/apps/fcm_service_account", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            PortalHtmlRenderer html,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Redirect("/auth?to=apps");
            }

            var appRecord = await apps.GetByOwnerUserIdAsync(session.UserId, ctx.RequestAborted);
            if (appRecord == null)
            {
                return Results.Redirect("/apps");
            }

            return Results.Content(html.RenderFcmPage(session, SerializeCreds(appRecord)), "text/html; charset=utf-8");
        });

        app.MapPost("/apps/fcm_service_account", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Json(new { text = "Authorization required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var form = await ReadFormSafeAsync(ctx);
            if (!VerifyCsrf(session, form?["hash"].ToString()))
            {
                return Results.Json(new { text = "Invalid form token. Please reload the page." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var file = form?.Files.GetFile("fcm_service_json");
            if (file == null || file.Length == 0 || file.Length > 64 * 1024)
            {
                return Results.Json(new { text = "Invalid service json file." }, statusCode: StatusCodes.Status400BadRequest);
            }

            string jsonContent;
            using (var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8))
            {
                jsonContent = await reader.ReadToEndAsync(ctx.RequestAborted);
            }

            var result = await apps.SaveFcmAsync(session.UserId, file.FileName, jsonContent, ctx.RequestAborted);
            if (!result.Ok)
            {
                return Results.Json(new { text = result.ErrorText }, statusCode: result.StatusCode);
            }

            return Results.Content(SerializeCreds(result.App), "application/json; charset=utf-8");
        });

        app.MapPost("/apps/fcm_service_account_delete", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Json(new { text = "Authorization required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var form = await ReadFormSafeAsync(ctx);
            if (!VerifyCsrf(session, form?["hash"].ToString()))
            {
                return Results.Json(new { text = "Invalid form token. Please reload the page." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var result = await apps.DeleteFcmAsync(session.UserId, ctx.RequestAborted);
            if (!result.Ok)
            {
                return Results.Json(new { text = result.ErrorText }, statusCode: result.StatusCode);
            }

            if (IsFetchRequest(ctx))
            {
                return Results.Content("true", "application/json; charset=utf-8");
            }

            return Results.Redirect("/apps");
        });

        app.MapGet("/apps/wns_cred", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            PortalHtmlRenderer html,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Redirect("/auth?to=apps");
            }

            var appRecord = await apps.GetByOwnerUserIdAsync(session.UserId, ctx.RequestAborted);
            if (appRecord == null)
            {
                return Results.Redirect("/apps");
            }

            return Results.Content(html.RenderWnsPage(session, appRecord, SerializeCreds(appRecord)), "text/html; charset=utf-8");
        });

        app.MapPost("/apps/wns_cred", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Json(new { text = "Authorization required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var form = await ReadFormSafeAsync(ctx);
            if (!VerifyCsrf(session, form?["hash"].ToString()))
            {
                return Results.Json(new { text = "Invalid form token. Please reload the page." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var result = await apps.SaveWnsAsync(
                session.UserId,
                form?["wns_package_sid"].ToString(),
                form?["wns_client_secret"].ToString(),
                ctx.RequestAborted);

            if (!result.Ok)
            {
                return Results.Json(
                    result.ErrorField != null
                        ? new { text = result.ErrorText, field = result.ErrorField }
                        : (object)new { text = result.ErrorText },
                    statusCode: result.StatusCode);
            }

            return Results.Content("true", "application/json; charset=utf-8");
        });

        app.MapPost("/apps/wns_cred_delete", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAppRepository apps,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Json(new { text = "Authorization required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var form = await ReadFormSafeAsync(ctx);
            if (!VerifyCsrf(session, form?["hash"].ToString()))
            {
                return Results.Json(new { text = "Invalid form token. Please reload the page." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var result = await apps.DeleteWnsAsync(session.UserId, ctx.RequestAborted);
            if (!result.Ok)
            {
                return Results.Json(new { text = result.ErrorText }, statusCode: result.StatusCode);
            }

            if (IsFetchRequest(ctx))
            {
                return Results.Content("true", "application/json; charset=utf-8");
            }

            return Results.Redirect("/apps");
        });

        app.MapGet("/delete", async (HttpContext ctx, IPortalAuthService auth, PortalHtmlRenderer html, IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Redirect("/auth?to=delete");
            }

            return Results.Content(html.RenderDeletePage(session), "text/html; charset=utf-8");
        });

        app.MapGet("/deactivate", async (HttpContext ctx, IPortalAuthService auth, PortalHtmlRenderer html, IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var session = await TryGetSessionAsync(ctx, auth, opts.CurrentValue);
            if (session == null)
            {
                return Results.Content(html.RenderAuthPage("/deactivate"), "text/html; charset=utf-8");
            }

            return Results.Content(html.RenderDeletePage(session), "text/html; charset=utf-8");
        });

        app.MapPost("/delete/do_delete", async (
            HttpContext ctx,
            IPortalAuthService auth,
            IPortalAccountDeletionService deletion,
            IOptionsMonitor<PortalOptions> opts) =>
        {
            SetNoStore(ctx);
            var cfg = opts.CurrentValue;
            var session = await TryGetSessionAsync(ctx, auth, cfg);
            if (session == null)
            {
                return Results.Json(new { text = "Authorization required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var form = await ReadFormSafeAsync(ctx);
            if (!VerifyCsrf(session, form?["hash"].ToString()))
            {
                return Results.Json(new { text = "Invalid form token. Please reload the page." }, statusCode: StatusCodes.Status403Forbidden);
            }

            var result = await deletion.DeleteAccountAsync(session, form?["message"].ToString(), ctx.RequestAborted);
            if (!result.Ok)
            {
                return Results.Json(new { text = result.ErrorText }, statusCode: result.StatusCode);
            }

            ClearSessionCookie(ctx, cfg);
            return Results.Content("true", "application/json; charset=utf-8");
        });

        // Clean vector fallback for flag icons when a browser falls back from emoji flags to /img/flags/XX.png.
        app.MapGet("/img/flags/{code}.png", (string code, HttpContext ctx) =>
        {
            var safe = new string((code ?? "GL").Where(char.IsAsciiLetter).Take(2).ToArray()).ToUpperInvariant();
            if (safe.Length == 0 || string.Equals(code, "globe", StringComparison.OrdinalIgnoreCase))
            {
                safe = "GL";
            }

            ctx.Response.Headers.CacheControl = "public, max-age=604800";
            var svg = safe == "GL"
                ? """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 20 20"><circle cx="10" cy="10" r="8" fill="none" stroke="#8e919b" stroke-width="1.5"/><path d="M2.5 10h15M10 2a11 11 0 0 1 0 16M10 2a11 11 0 0 0 0 16" fill="none" stroke="#8e919b" stroke-width="1.3"/></svg>"""
                : $"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 20 20"><rect x="1" y="3" width="18" height="14" rx="3" fill="#e8f5fd" stroke="#1d98dc" stroke-width="1"/><text x="10" y="13" text-anchor="middle" font-family="-apple-system,Segoe UI,sans-serif" font-size="8" font-weight="700" fill="#0e8ed4">{safe}</text></svg>""";
            return Results.Content(svg, "image/svg+xml; charset=utf-8");
        });
    }

    private static async Task<PortalSession?> TryGetSessionAsync(HttpContext ctx, IPortalAuthService auth, PortalOptions cfg)
    {
        if (!ctx.Request.Cookies.TryGetValue(cfg.SessionCookieName, out var token) || string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        return await auth.GetSessionAsync(token, ctx.RequestAborted);
    }

    private static void ClearSessionCookie(HttpContext ctx, PortalOptions cfg)
    {
        ctx.Response.Cookies.Append(cfg.SessionCookieName, "DELETED", new CookieOptions
        {
            HttpOnly = true,
            Secure = cfg.SecureCookies && ctx.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = DateTimeOffset.UnixEpoch.AddSeconds(1)
        });
    }

    private static bool VerifyCsrf(PortalSession session, string? submittedHash)
    {
        if (string.IsNullOrEmpty(submittedHash) || string.IsNullOrEmpty(session.CsrfHash))
        {
            return false;
        }

        var a = Encoding.UTF8.GetBytes(session.CsrfHash);
        var b = Encoding.UTF8.GetBytes(submittedHash.Trim());
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static async Task<IFormCollection?> ReadFormSafeAsync(HttpContext ctx)
    {
        if (!ctx.Request.HasFormContentType)
        {
            return null;
        }

        try
        {
            return await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsFetchRequest(HttpContext ctx) =>
        string.Equals(ctx.Request.Headers["X-Requested-With"], "fetch", StringComparison.OrdinalIgnoreCase);

    private static void SetNoStore(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.Pragma = "no-cache";
    }

    private static string ExtractPreferredLang(HttpContext ctx)
    {
        var header = ctx.Request.Headers.AcceptLanguage.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return "en";
        }

        var first = header.Split(',')[0].Split(';')[0].Trim();
        return first.StartsWith("ru", StringComparison.OrdinalIgnoreCase) ? "ru" : "en";
    }

    private static string SerializeCreds(PortalAppRecord? app)
    {
        var payload = new
        {
            fcm = app?.Fcm != null
                ? (object)new { name = app.Fcm.Name, project = app.Fcm.Project, email = app.Fcm.Email }
                : false,
            wns = app?.Wns != null
                ? (object)new { sid = app.Wns.Sid }
                : false
        };
        return JsonSerializer.Serialize(payload);
    }
}
