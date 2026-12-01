using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace PluginSynode.Synode
{
    /// <summary>Failed plugin API request. <see cref="Status"/> is 0 when the server could not be reached.</summary>
    public sealed class SynodeHttpException : Exception
    {
        public SynodeHttpException(int status, string code, string description, bool retryable)
            : base(string.IsNullOrEmpty(description) ? code : description)
        {
            Status = status;
            Code = code;
            Description = string.IsNullOrEmpty(description) ? code : description;
            Retryable = retryable;
        }

        public int Status { get; private set; }

        public string Code { get; private set; }

        public string Description { get; private set; }

        public bool Retryable { get; private set; }
    }

    /// <summary>
    /// Small synchronous JSON / binary HTTP client for the Synode plugin API (same behavior as synode_http.py):
    /// redirects are never followed (a Bearer token cannot be forwarded to another host), no proxy for this
    /// computer, errors are parsed from <c>{error, error_description | message}</c>, responses are limited to 1 MB.
    /// </summary>
    public static class SynodeHttp
    {
        public const int MaxResponseBytes = 1024 * 1024;
        private const string UserAgent = "Mozilla/5.0 (compatible; SynodeSolidWorksAddin/1.0)";

        static SynodeHttp()
        {
            try
            {
                // .NET Framework 4.8 may default to older protocols depending on the registry: allow TLS 1.2.
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch (NotSupportedException)
            {
            }
        }

        public static string ToJson(object value)
        {
            return new JavaScriptSerializer().Serialize(value);
        }

        /// <summary>Parses a JSON object; returns null when <paramref name="text"/> is not a JSON object.</summary>
        public static Dictionary<string, object> ParseObject(string text)
        {
            try
            {
                return new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object>;
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        /// <summary>
        /// Sends a request and returns the JSON object of a 2xx response (empty body = empty object).
        /// <paramref name="body"/> is sent as JSON, otherwise <paramref name="data"/> as application/octet-stream.
        /// </summary>
        public static Dictionary<string, object> RequestJson(string method, string url, object body = null, byte[] data = null,
            IDictionary<string, string> headers = null, double timeoutSeconds = 30, CancellationToken cancel = default(CancellationToken))
        {
            cancel.ThrowIfCancellationRequested();
            var uri = new Uri(url);
            string host = uri.Authority;
            byte[] payload = null;
            string contentType = null;
            if (body != null)
            {
                payload = Encoding.UTF8.GetBytes(ToJson(body));
                contentType = "application/json";
            }
            else if (data != null)
            {
                payload = data;
                contentType = "application/octet-stream";
            }

            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.Method = method;
            request.AllowAutoRedirect = false;
            request.Accept = "application/json";
            request.UserAgent = UserAgent;
            request.KeepAlive = true;
            request.ServicePoint.Expect100Continue = false;
            int timeoutMs = (int)Math.Min(int.MaxValue, Math.Max(1000, timeoutSeconds * 1000));
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
            if (SynodeSettings.IsLoopbackHost(uri.Host))
            {
                request.Proxy = null;
            }
            if (headers != null)
            {
                foreach (var header in headers)
                {
                    request.Headers[header.Key] = header.Value;
                }
            }

            int status;
            byte[] raw;
            using (cancel.Register(request.Abort))
            {
                try
                {
                    if (payload != null)
                    {
                        request.ContentType = contentType;
                        request.ContentLength = payload.Length;
                        using (Stream stream = request.GetRequestStream())
                        {
                            stream.Write(payload, 0, payload.Length);
                        }
                    }
                    else if (method != "GET" && method != "HEAD")
                    {
                        request.ContentLength = 0;
                    }
                    using (var response = (HttpWebResponse)request.GetResponse())
                    {
                        status = (int)response.StatusCode;
                        raw = ReadLimited(response, status, true);
                    }
                }
                catch (WebException ex)
                {
                    cancel.ThrowIfCancellationRequested();
                    var response = ex.Response as HttpWebResponse;
                    if (response == null)
                    {
                        if (ex.Status == WebExceptionStatus.Timeout)
                        {
                            throw new SynodeHttpException(0, "timeout", host + " did not respond in time.", true);
                        }
                        throw new SynodeHttpException(0, "network_error", "Cannot connect to " + host + ": " + ex.Message, true);
                    }
                    using (response)
                    {
                        status = (int)response.StatusCode;
                        raw = ReadLimited(response, status, false);
                    }
                }
                catch (IOException ex)
                {
                    cancel.ThrowIfCancellationRequested();
                    throw new SynodeHttpException(0, "network_error", "The connection to " + host + " failed: " + ex.Message, true);
                }
            }

            if (status >= 300 && status < 400)
            {
                throw new SynodeHttpException(status, "unexpected_redirect", "The server at " + host
                    + " answered with a redirect (HTTP " + status + "). Check 'synode_web_url' in the Synode settings.", false);
            }
            if (status < 200 || status >= 300)
            {
                throw ErrorFromBody(status, raw);
            }
            if (raw.Length == 0)
            {
                return new Dictionary<string, object>();
            }
            Dictionary<string, object> result = ParseObject(DecodeUtf8(raw));
            if (result == null)
            {
                throw new SynodeHttpException(status, "invalid_response", "The server at " + host + " did not answer like the Synode plugin API.", false);
            }
            return result;
        }

        private static byte[] ReadLimited(HttpWebResponse response, int status, bool strict)
        {
            using (Stream stream = response.GetResponseStream())
            using (var buffer = new MemoryStream())
            {
                if (stream == null)
                {
                    return new byte[0];
                }
                var chunk = new byte[16384];
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    int keep = (int)Math.Min(read, MaxResponseBytes + 1 - buffer.Length);
                    buffer.Write(chunk, 0, keep);
                    if (buffer.Length > MaxResponseBytes)
                    {
                        if (strict)
                        {
                            throw new SynodeHttpException(status, "invalid_response", "The server response is too large.", false);
                        }
                        buffer.SetLength(MaxResponseBytes);
                        break;
                    }
                }
                return buffer.ToArray();
            }
        }

        private static string DecodeUtf8(byte[] raw)
        {
            try
            {
                return new UTF8Encoding(false, true).GetString(raw);
            }
            catch (ArgumentException)
            {
                return string.Empty;
            }
        }

        internal static SynodeHttpException ErrorFromBody(int status, byte[] raw)
        {
            string code = "http_" + status;
            string description = string.Empty;
            Dictionary<string, object> body = raw.Length > 0 ? ParseObject(DecodeUtf8(raw)) : null;
            if (body != null)
            {
                string error = GetString(body, "error");
                if (!string.IsNullOrEmpty(error))
                {
                    code = error;
                }
                foreach (string key in new[] { "error_description", "message" })
                {
                    string text = GetString(body, key);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        description = text.Trim();
                        break;
                    }
                }
            }
            if (description.Length == 0)
            {
                description = "The server answered HTTP " + status + ".";
            }
            return new SynodeHttpException(status, code, description, status >= 500 || status == 429);
        }

        internal static string GetString(IDictionary<string, object> data, string key)
        {
            object value;
            return data != null && data.TryGetValue(key, out value) ? value as string : null;
        }
    }
}
