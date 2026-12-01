using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace PluginSynode.Synode
{
    /// <summary>What the browser brought back to the loopback redirect: a code, or an OAuth error (e.g. access_denied).</summary>
    public sealed class OAuthCallbackResult
    {
        public string Code { get; set; }

        public string Error { get; set; }

        public string ErrorDescription { get; set; }
    }

    /// <summary>
    /// One browser login attempt: OAuth 2.0 Authorization Code + PKCE for native apps (RFC 7636, RFC 8252),
    /// same flow as oauth.py of the Autodesk Fusion add-in.
    /// A one-shot HTTP receiver listens on 127.0.0.1 (random port, <see cref="TcpListener"/>, so no URL ACL is
    /// needed); only <c>GET /callback</c> with the expected <c>state</c> completes the login. Requests with another
    /// state (old tab, forged request) are answered with an error page and ignored. The code is never logged.
    /// </summary>
    public sealed class OAuthLogin : IDisposable
    {
        public const string CallbackPath = "/callback";
        private const int MaxRequestBytes = 16 * 1024;
        private const int ClientTimeoutMs = 10000;
        private const string AppName = "SolidWorks";

        private readonly TcpListener _listener;
        private readonly object _sync = new object();
        private readonly ManualResetEvent _done = new ManualResetEvent(false);
        private OAuthCallbackResult _result;
        private bool _disposed;

        public OAuthLogin(string webUrl, string locale, string clientId)
        {
            WebUrl = webUrl.TrimEnd('/');
            ClientId = clientId;
            CodeVerifier = GenerateCodeVerifier();
            State = GenerateState();
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Server.ExclusiveAddressUse = true;
            _listener.Start(16);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            RedirectUri = "http://127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture) + CallbackPath;
            AuthorizeUrl = BuildAuthorizeUrl(WebUrl, locale, clientId, RedirectUri, State, CodeChallengeS256(CodeVerifier));
        }

        public string WebUrl { get; private set; }

        public string ClientId { get; private set; }

        public string CodeVerifier { get; private set; }

        public string State { get; private set; }

        public int Port { get; private set; }

        public string RedirectUri { get; private set; }

        public string AuthorizeUrl { get; private set; }

        // ------------------------------------------------------------------ PKCE
        /// <summary>86 characters of [A-Za-z0-9_-] (RFC 7636: 43-128 unreserved characters).</summary>
        public static string GenerateCodeVerifier()
        {
            return Base64Url(RandomBytes(64));
        }

        public static string GenerateState()
        {
            return Base64Url(RandomBytes(32));
        }

        public static string CodeChallengeS256(string verifier)
        {
            using (var sha = SHA256.Create())
            {
                return Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            }
        }

        public static string Base64Url(byte[] data)
        {
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public static string BuildAuthorizeUrl(string webUrl, string locale, string clientId, string redirectUri, string state, string codeChallenge)
        {
            var query = new StringBuilder();
            AppendQuery(query, "client_id", clientId);
            AppendQuery(query, "redirect_uri", redirectUri);
            AppendQuery(query, "state", state);
            AppendQuery(query, "code_challenge", codeChallenge);
            AppendQuery(query, "code_challenge_method", "S256");
            AppendQuery(query, "response_type", "code");
            return webUrl.TrimEnd('/') + "/" + locale + "/plugin/authorize?" + query;
        }

        /// <summary>Constant-time comparison of the received state with the expected one.</summary>
        public static bool StateMatches(string received, string expected)
        {
            if (string.IsNullOrEmpty(received) || string.IsNullOrEmpty(expected))
            {
                return false;
            }
            byte[] a = Encoding.UTF8.GetBytes(received);
            byte[] b = Encoding.UTF8.GetBytes(expected);
            if (a.Length != b.Length)
            {
                return false;
            }
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
            {
                diff |= a[i] ^ b[i];
            }
            return diff == 0;
        }

        private static byte[] RandomBytes(int count)
        {
            var bytes = new byte[count];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            return bytes;
        }

        private static void AppendQuery(StringBuilder query, string key, string value)
        {
            if (query.Length > 0)
            {
                query.Append('&');
            }
            query.Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
        }

        // ------------------------------------------------------- loopback receiver
        /// <summary>
        /// Waits until the browser comes back with the expected state. Throws <see cref="AuthException"/> on timeout
        /// and <see cref="OperationCanceledException"/> when <paramref name="cancel"/> is signaled.
        /// </summary>
        public OAuthCallbackResult WaitForCallback(TimeSpan timeout, CancellationToken cancel)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                lock (_sync)
                {
                    if (_result != null)
                    {
                        return _result;
                    }
                    if (_disposed)
                    {
                        throw new OperationCanceledException("Login cancelled.");
                    }
                }
                cancel.ThrowIfCancellationRequested();
                if (watch.Elapsed >= timeout)
                {
                    Logger.Warn("Synode login callback_timeout.");
                    throw new AuthException("The Synode login timed out after " + ((int)timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture)
                        + " seconds. Click 'Login to Synode' to try again.");
                }
                TcpClient client = null;
                try
                {
                    if (_listener.Pending())
                    {
                        client = _listener.AcceptTcpClient();
                    }
                }
                catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
                {
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            throw new OperationCanceledException("Login cancelled.");
                        }
                    }
                    throw new AuthException("The Synode login receiver on 127.0.0.1 stopped: " + ex.Message);
                }
                if (client != null)
                {
                    TcpClient accepted = client;
                    ThreadPool.QueueUserWorkItem(_ => HandleClient(accepted));
                }
                else
                {
                    _done.WaitOne(50);
                }
            }
        }

        private bool Finish(OAuthCallbackResult result)
        {
            lock (_sync)
            {
                if (_result != null)
                {
                    return false;
                }
                _result = result;
            }
            _done.Set();
            return true;
        }

        private void HandleClient(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = ClientTimeoutMs;
                    client.SendTimeout = ClientTimeoutMs;
                    NetworkStream stream = client.GetStream();
                    string requestLine = ReadRequestHead(stream);
                    if (requestLine == null)
                    {
                        return; // idle / speculative connection of the browser
                    }
                    int status;
                    string page;
                    Respond(requestLine, out status, out page);
                    WriteResponse(stream, status, page);
                }
            }
            catch (Exception ex)
            {
                // Never log the request line: it contains the authorization code.
                Logger.Warn("Synode login receiver: a browser request failed (" + ex.GetType().Name + ").");
            }
        }

        private void Respond(string requestLine, out int status, out string page)
        {
            string[] parts = requestLine.Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            {
                status = 400;
                page = Page("Bad request", "This address is only used to finish the Synode login.", false);
                return;
            }
            string target = parts[1];
            int q = target.IndexOf('?');
            string path = q >= 0 ? target.Substring(0, q) : target;
            if (path != CallbackPath)
            {
                status = 404;
                page = Page("Not found", "This address is only used to finish the Synode login.", false);
                return;
            }
            if (parts[0] != "GET")
            {
                status = 405;
                page = Page("Not allowed", "This address is only used to finish the Synode login.", false);
                return;
            }
            Dictionary<string, string> query = ParseQuery(q >= 0 ? target.Substring(q + 1) : string.Empty);
            if (!StateMatches(Get(query, "state"), State))
            {
                Logger.Warn("Synode login invalid_state on callback.");
                status = 400;
                page = Page("Login request not recognized", "This response does not belong to the current login attempt. Start the login again from "
                    + AppName + ".", false);
                return;
            }
            string error = Get(query, "error");
            string code = Get(query, "code");
            bool accepted;
            if (!string.IsNullOrEmpty(error))
            {
                accepted = Finish(new OAuthCallbackResult { Error = Truncate(error, 100), ErrorDescription = Truncate(Get(query, "error_description"), 500) });
                page = Page("Login cancelled", "You can close this tab and return to " + AppName + ".", false);
            }
            else if (!string.IsNullOrEmpty(code))
            {
                accepted = Finish(new OAuthCallbackResult { Code = code });
                page = Page("Connected to Synode", "You can close this tab and return to " + AppName + ".", true);
            }
            else
            {
                status = 400;
                page = Page("Login failed", "The login response is incomplete. Start the login again from " + AppName + ".", false);
                return;
            }
            if (!accepted)
            {
                page = Page("Already completed", "This login was already completed. You can close this tab.", true);
            }
            status = 200;
        }

        /// <summary>Reads the request head (up to the empty line); returns its first line, or null if nothing was sent.</summary>
        private static string ReadRequestHead(NetworkStream stream)
        {
            var buffer = new byte[MaxRequestBytes];
            int length = 0;
            while (length < buffer.Length)
            {
                int read;
                try
                {
                    read = stream.Read(buffer, length, buffer.Length - length);
                }
                catch (System.IO.IOException)
                {
                    break;
                }
                if (read <= 0)
                {
                    break;
                }
                length += read;
                if (IndexOf(buffer, length, "\r\n\r\n") >= 0)
                {
                    break;
                }
            }
            if (length == 0)
            {
                return null;
            }
            int end = IndexOf(buffer, length, "\r\n");
            return Encoding.ASCII.GetString(buffer, 0, end >= 0 ? end : length);
        }

        private static int IndexOf(byte[] buffer, int length, string marker)
        {
            for (int i = 0; i + marker.Length <= length; i++)
            {
                bool match = true;
                for (int j = 0; j < marker.Length && match; j++)
                {
                    match = buffer[i + j] == marker[j];
                }
                if (match)
                {
                    return i;
                }
            }
            return -1;
        }

        private static void WriteResponse(NetworkStream stream, int status, string page)
        {
            byte[] body = Encoding.UTF8.GetBytes(page);
            string reason = status == 200 ? "OK" : status == 404 ? "Not Found" : status == 405 ? "Method Not Allowed" : "Bad Request";
            string head = "HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n"
                + "Content-Type: text/html; charset=utf-8\r\n"
                + "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n"
                + "Cache-Control: no-store\r\n"
                + "X-Content-Type-Options: nosniff\r\n"
                + "Referrer-Policy: no-referrer\r\n"
                + "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'\r\n"
                + "Connection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        internal static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in query.Split('&'))
            {
                if (pair.Length == 0)
                {
                    continue;
                }
                int eq = pair.IndexOf('=');
                string key = Unescape(eq >= 0 ? pair.Substring(0, eq) : pair);
                string value = eq >= 0 ? Unescape(pair.Substring(eq + 1)) : string.Empty;
                if (!result.ContainsKey(key))
                {
                    result[key] = value;
                }
            }
            return result;
        }

        private static string Unescape(string value)
        {
            try
            {
                return Uri.UnescapeDataString(value.Replace('+', ' '));
            }
            catch (UriFormatException)
            {
                return value;
            }
        }

        private static string Get(Dictionary<string, string> query, string key)
        {
            string value;
            return query.TryGetValue(key, out value) ? value : string.Empty;
        }

        private static string Truncate(string value, int max)
        {
            value = value ?? string.Empty;
            return value.Length > max ? value.Substring(0, max) : value;
        }

        private static string Page(string title, string text, bool ok)
        {
            return "<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n"
                + "<title>" + WebUtility.HtmlEncode(title) + " - Synode for SolidWorks</title>\n"
                + "<style>body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;"
                + "font-family:-apple-system,\"Segoe UI\",Roboto,Helvetica,Arial,sans-serif;color:#fff;background:linear-gradient(180deg,#000000,#2B575D)}"
                + "main{max-width:480px;margin:24px;padding:40px 32px;border-radius:10px;background:rgba(17,24,39,.85);text-align:center}"
                + "h1{font-size:22px;margin:0 0 12px}p{margin:0;line-height:1.5;color:#d1d5db}"
                + ".mark{font-size:44px;line-height:1;margin-bottom:16px;color:" + (ok ? "#4CAF50" : "#FB8C00") + "}</style></head>\n"
                + "<body><main><div class=\"mark\">" + (ok ? "&#10003;" : "&#9888;") + "</div><h1>" + WebUtility.HtmlEncode(title)
                + "</h1><p>" + WebUtility.HtmlEncode(text) + "</p></main></body></html>\n";
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
            }
            try
            {
                _listener.Stop();
            }
            catch (SocketException)
            {
            }
            _done.Set();
        }
    }
}
