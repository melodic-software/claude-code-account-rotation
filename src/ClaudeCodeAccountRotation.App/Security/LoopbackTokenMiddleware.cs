using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace ClaudeCodeAccountRotation.App.Security;

/// <summary>
/// Requires this process's loopback token on every route except the liveness
/// probe and the static assets the page loads before it has a token: the
/// script, the stylesheet, the icon, and the fonts under <c>/fonts</c>.
/// The document itself loads either way: a missing or wrong credential returns
/// the page with an empty token element, and a matching one embeds the token.
/// A query string is never a credential.
/// </summary>
internal sealed class LoopbackTokenMiddleware(RequestDelegate next)
{
    internal const string CookieName = "ccar-instance";

    private const string Placeholder = "<meta name=\"ccar-instance-token\" content=\"\">";

    private static readonly byte[] _unauthorizedBody = "{\"error\":\"unauthorized\"}"u8.ToArray();

    public async Task InvokeAsync(
        HttpContext context,
        InstanceLock instance,
        ClaudeCodeAccountRotationConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(configuration);

        if (context.Request.Path.StartsWithSegments("/api/peer/v2", StringComparison.Ordinal))
        {
            if (await AuthenticatePeerAsync(context))
            {
                await next(context);
            }

            return;
        }

        if (IsOpen(context.Request))
        {
            await next(context);
            return;
        }

        Presented bearer = ReadBearer(context.Request);
        Presented cookie = ReadCookie(context.Request);
        bool bearerMatches = !bearer.IsPresent || instance.MatchesPresented(bearer.Value);
        bool cookieMatches = !cookie.IsPresent || instance.MatchesPresented(cookie.Value);
        bool authorized = (bearer.IsPresent || cookie.IsPresent) && bearerMatches && cookieMatches;

        if (configuration.Role != RotationRole.Follower && IsDocument(context.Request))
        {
            await WriteDocumentAsync(context, instance, authorized, bearer.IsPresent, cookie.IsPresent);
            return;
        }

        if (!authorized)
        {
            if (cookie.IsPresent)
            {
                ClearCookie(context.Response);
            }

            await WriteUnauthorizedAsync(context);
            return;
        }

        if (bearer.IsPresent)
        {
            SetCookie(context.Response, instance.Token);
        }

        await next(context);
    }

    /// <summary>Whether the signed peer request may go on; a refusal has already been written to the response.</summary>
    private static async Task<bool> AuthenticatePeerAsync(HttpContext context)
    {
        PeerRequestAuthenticator? peerAuthenticator = context.RequestServices.GetService<PeerRequestAuthenticator>();
        if (peerAuthenticator is null)
        {
            await WriteUnauthorizedAsync(context);
            return false;
        }

        if (context.Request.ContentLength > PeerRequestAuthenticator.MaxBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(new { error = "peer request body exceeds maximum size" }, context.RequestAborted);
            return false;
        }

        context.Request.EnableBuffering(
            bufferThreshold: PeerRequestAuthenticator.MaxBodyBytes,
            bufferLimit: PeerRequestAuthenticator.MaxBodyBytes + PeerRequestAuthenticator.BufferHeadroomBytes);

        Result<AuthenticatedPeerContext, (int StatusCode, string Error)> peerIdentity =
            await peerAuthenticator.AuthenticateIdentityAsync(context, context.RequestAborted);
        if (peerIdentity.IsFailure)
        {
            context.Response.StatusCode = peerIdentity.Error.StatusCode;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(new { error = peerIdentity.Error.Error }, context.RequestAborted);
            return false;
        }

        return true;
    }

    private static bool IsOpen(HttpRequest request) =>
        HttpMethods.IsGet(request.Method)
        && (request.Path.Value is "/healthz" or "/app.js" or "/app.css" or "/favicon.svg"
                or "/modules/views.css" or "/modules/drawer.css" or "/modules/overlays.css"
                or "/modules/fleet-peers.css" or "/modules/studio.css"
            || request.Path.StartsWithSegments("/fonts", StringComparison.Ordinal));

    private static bool IsDocument(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && request.Path.Value == "/";

    private static Presented ReadBearer(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(HeaderNames.Authorization, out StringValues values) || values.Count == 0)
        {
            return Presented.Absent;
        }

        if (values.Count == 1
            && AuthenticationHeaderValue.TryParse(values.ToString(), out AuthenticationHeaderValue? header)
            && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            && header.Parameter is { Length: > 0 } parameter)
        {
            return new Presented(true, parameter);
        }

        return new Presented(true, string.Empty);
    }

    private static Presented ReadCookie(HttpRequest request) =>
        request.Cookies.TryGetValue(CookieName, out string? value)
            ? new Presented(true, value ?? string.Empty)
            : Presented.Absent;

    private static async Task WriteDocumentAsync(HttpContext context, InstanceLock instance, bool authorized, bool bearerPresented, bool cookiePresented)
    {
        string? html = DocumentHtml(authorized ? instance.Token : null);
        if (html is null)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync("the dashboard page is missing its instance token element", context.RequestAborted);
            return;
        }

        if (authorized && bearerPresented)
        {
            SetCookie(context.Response, instance.Token);
        }
        else if (!authorized && cookiePresented)
        {
            ClearCookie(context.Response);
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(html), context.RequestAborted);
    }

    /// <summary>
    /// The embedded page with the token element filled or left empty. Null when
    /// the placeholder is missing or repeated, which is a broken executable
    /// rather than a page with nowhere to put the token.
    /// </summary>
    private static string? DocumentHtml(string? token)
    {
        string html = EmbeddedPage.IndexHtml;
        int at = html.IndexOf(Placeholder, StringComparison.Ordinal);
        if (at < 0 || html.IndexOf(Placeholder, at + Placeholder.Length, StringComparison.Ordinal) >= 0)
        {
            return null;
        }

        if (token is null)
        {
            return html;
        }

        string element = "<meta name=\"ccar-instance-token\" content=\"" + HtmlEncoder.Default.Encode(token) + "\">";
        return html[..at] + element + html[(at + Placeholder.Length)..];
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2092:Creating cookies without the secure flag is security-sensitive", Justification = "The dashboard is served over plain HTTP on loopback only (LoopbackHostMiddleware); there is no HTTPS endpoint, so a Secure cookie would not be sent back.")]
    private static void SetCookie(HttpResponse response, string token) =>
        response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Strict,
            Path = "/",
            Secure = false,
        });

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S2092:Creating cookies without the secure flag is security-sensitive", Justification = "Deletes the cookie SetCookie wrote; the attributes must match it, and the loopback dashboard has no HTTPS endpoint.")]
    private static void ClearCookie(HttpResponse response) =>
        response.Cookies.Delete(CookieName, new CookieOptions
        {
            HttpOnly = true,
            SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Strict,
            Path = "/",
            Secure = false,
        });

    private static Task WriteUnauthorizedAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Append(HeaderNames.WWWAuthenticate, "Bearer");
        context.Response.ContentType = "application/json";
        return context.Response.Body.WriteAsync(_unauthorizedBody, context.RequestAborted).AsTask();
    }

    private readonly record struct Presented(bool IsPresent, string Value)
    {
        public static Presented Absent => new(false, string.Empty);
    }
}
