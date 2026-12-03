using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using PluginSynode;

namespace PluginSynode.Synode
{
    /// <summary>Progress of a long operation: <paramref name="percent"/> 0-100, or negative when unknown.</summary>
    public delegate void ProgressCallback(int percent, string message);

    /// <summary>Result of a successful Asset Library upload.</summary>
    public sealed class SynodeUploadResult
    {
        public string AssetId { get; set; }

        public string Name { get; set; }

        public long Size { get; set; }

        public string AssetLibraryUrl { get; set; }

        public string ViewerUrl { get; set; }
    }

    /// <summary>
    /// Connection of the add-in to Synode Projects (port of synode_client.py of the Autodesk Fusion add-in):
    /// browser login (<see cref="OAuthLogin"/>), saved session (<see cref="TokenStore"/>) with automatic refresh,
    /// and chunked GLB upload to the Asset Library of the workspace chosen at login. No SolidWorks API call,
    /// so it can run on a worker thread. Thread safe.
    /// </summary>
    public sealed class SynodeClient
    {
        public const string HealthPath = "/plugin-api/health";
        public const string HealthService = "synode-plugin-api";
        public const string TokenPath = "/plugin-api/oauth/token";
        public const string MePath = "/plugin-api/me";
        public const string UploadsPath = "/plugin-api/assets/uploads";
        public const string ThumbnailPathFormat = "/plugin-api/assets/{0}/thumbnail";
        public const string ChunkPathFormat = "/plugin-api/assets/uploads/chunks/{0}";
        public const string UploadTokenHeader = "X-Synode-Upload-Token";
        public const string AssetLibraryPath = "/asset-library";

        public const double RequestTimeoutSeconds = 30;
        public const double HealthTimeoutSeconds = 10;
        public const double RefreshMarginSeconds = 60;
        public const double MinValidSeconds = 5;
        public const double DefaultExpiresInSeconds = 900;
        public const double MaxExpiresInSeconds = 30 * 24 * 3600;
        private static readonly int[] RetryDelaysMs = { 1000, 2000, 4000 };

        public const long MinGlbBytes = 20;
        public const long MaxGlbBytes = 1024L * 1024 * 1024;
        public const long MaxChunkBytes = 64L * 1024 * 1024;
        public const int MaxAssetNameLength = 200;
        private const uint GlbMagic = 0x46546C67; // "glTF"
        private const uint GlbChunkJson = 0x4E4F534A; // "JSON"
        private const int GlbHeaderBytes = 20;

        private const string SettingsHint = "'synode_web_url' in the Synode settings (settings.json)";
        private static readonly Regex ControlCharacters = new Regex("[\\x00-\\x1f\\x7f]");
        private static readonly Regex Whitespace = new Regex("\\s+");

        private readonly object _sync = new object();
        private readonly TokenStore _store;
        private SynodeSession _session;
        private bool _loaded;

        public SynodeClient(SynodeSettings settings, TokenStore store = null)
        {
            if (settings == null)
            {
                throw new ArgumentNullException("settings");
            }
            Settings = settings;
            WebUrl = settings.WebUrl.TrimEnd('/');
            _store = store ?? new TokenStore();
        }

        public SynodeSettings Settings { get; private set; }

        public string WebUrl { get; private set; }

        /// <summary>Set when the session could only be kept in memory (lost when SolidWorks closes).</summary>
        public string StorageWarning { get; private set; }

        // ------------------------------------------------------------- session
        /// <summary>The saved session, if it was created for the configured Synode address and client id (copy).</summary>
        public SynodeSession Session
        {
            get
            {
                lock (_sync)
                {
                    SynodeSession session = CurrentSession();
                    return session == null ? null : session.Clone();
                }
            }
        }

        public bool IsLoggedIn
        {
            get
            {
                SynodeSession session = Session;
                return session != null && (!string.IsNullOrEmpty(session.RefreshToken) || Remaining(session) > MinValidSeconds);
            }
        }

        public string UserLabel
        {
            get
            {
                SynodeSession session = Session ?? new SynodeSession();
                string name = (session.UserName ?? string.Empty).Trim();
                string email = (session.UserEmail ?? string.Empty).Trim();
                if (name.Length > 0 && email.Length > 0 && name != email)
                {
                    return name + " (" + email + ")";
                }
                return name.Length > 0 ? name : email.Length > 0 ? email : "Synode user";
            }
        }

        public string WorkspaceLabel
        {
            get
            {
                SynodeSession session = Session ?? new SynodeSession();
                var names = new List<string>();
                foreach (string value in new[] { session.OrganizationName, session.WorkspaceName })
                {
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        names.Add(value.Trim());
                    }
                }
                return names.Count > 0 ? string.Join(" / ", names) : (session.WorkspaceId ?? string.Empty);
            }
        }

        /// <summary>Forgets the session on this computer (the next upload asks to log in again).</summary>
        public void Logout()
        {
            lock (_sync)
            {
                try
                {
                    _store.Clear();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new SynodeException("The saved Synode session could not be deleted (" + ex.Message + "):\n" + _store.Path);
                }
                _session = null;
                _loaded = true;
            }
        }

        private SynodeSession CurrentSession()
        {
            if (!_loaded)
            {
                _loaded = true;
                SynodeSession stored = _store.Load();
                if (stored != null && stored.WebUrl == WebUrl && stored.ClientId == Settings.ClientId)
                {
                    _session = stored;
                }
            }
            return _session;
        }

        // --------------------------------------------------------------- login
        /// <summary>Checks that <c>synode_web_url</c> is Synode Projects with the plugin API, before the browser is opened.</summary>
        public void CheckServer(CancellationToken cancel = default(CancellationToken))
        {
            Dictionary<string, object> health;
            try
            {
                health = SynodeHttp.RequestJson("GET", WebUrl + HealthPath, timeoutSeconds: HealthTimeoutSeconds, cancel: cancel);
            }
            catch (SynodeHttpException ex)
            {
                if (ex.Status == 0)
                {
                    throw new SynodeException("Cannot reach Synode Projects at " + WebUrl + ". Check that it is running and "
                        + SettingsHint + ".\n\n" + ex.Description);
                }
                health = null;
            }
            if (SynodeHttp.GetString(health, "service") != HealthService)
            {
                throw new SynodeException(WebUrl + " did not answer like Synode Projects with the plugin API (/plugin-api). Check " + SettingsHint + ".");
            }
        }

        /// <summary>Prepares a browser login: open <see cref="OAuthLogin.AuthorizeUrl"/>, then call <see cref="CompleteLogin"/>.</summary>
        public OAuthLogin StartLogin()
        {
            try
            {
                return new OAuthLogin(WebUrl, Settings.Locale, Settings.ClientId);
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                throw new AuthException("Cannot prepare the Synode login: the add-in could not listen on 127.0.0.1 (" + ex.Message + ").");
            }
        }

        /// <summary>Waits for the browser (auth_timeout_seconds), exchanges the code for a session and saves it.</summary>
        public SynodeSession CompleteLogin(OAuthLogin flow, CancellationToken cancel = default(CancellationToken))
        {
            OAuthCallbackResult result = flow.WaitForCallback(TimeSpan.FromSeconds(Settings.AuthTimeoutSeconds), cancel);
            if (!string.IsNullOrEmpty(result.Error))
            {
                if (result.Error == "access_denied")
                {
                    throw new AuthException("The Synode login was cancelled in the web browser.");
                }
                throw new AuthException("The Synode login failed: " + (string.IsNullOrEmpty(result.ErrorDescription) ? result.Error : result.ErrorDescription));
            }
            if (string.IsNullOrEmpty(result.Code))
            {
                throw new AuthException("Synode did not return an authorization code. Try again.");
            }
            Dictionary<string, object> response;
            try
            {
                response = SynodeHttp.RequestJson("POST", WebUrl + TokenPath, new Dictionary<string, object>
                {
                    { "grant_type", "authorization_code" },
                    { "client_id", flow.ClientId },
                    { "redirect_uri", flow.RedirectUri },
                    { "code", result.Code },
                    { "code_verifier", flow.CodeVerifier }
                }, timeoutSeconds: RequestTimeoutSeconds, cancel: cancel);
            }
            catch (SynodeHttpException ex)
            {
                if (ex.Code == "invalid_grant" || ex.Code == "invalid_request" || ex.Code == "unauthorized_client")
                {
                    throw new AuthException("The Synode login could not be completed: " + ex.Description + " Try again.");
                }
                throw Translate(ex);
            }
            SynodeSession session = SessionFrom(response, new SynodeSession());
            Remember(session);
            Logger.Info("Logged in to Synode as " + UserLabel + " (workspace " + (WorkspaceLabel.Length > 0 ? WorkspaceLabel : "-") + ").");
            return session.Clone();
        }

        // -------------------------------------------------------------- tokens
        /// <summary>Returns a valid access token; it is refreshed when it expires within a minute (or when forced).</summary>
        public string AccessToken(bool forceRefresh = false, CancellationToken cancel = default(CancellationToken))
        {
            lock (_sync)
            {
                SynodeSession session = CurrentSession();
                if (session == null)
                {
                    throw new AuthException("You are not logged in to Synode. Click 'Login to Synode' first.");
                }
                double remaining = Remaining(session);
                if (!forceRefresh && remaining > RefreshMarginSeconds)
                {
                    return session.AccessToken;
                }
                bool stillValid = !forceRefresh && remaining > MinValidSeconds;
                if (string.IsNullOrEmpty(session.RefreshToken))
                {
                    if (stillValid)
                    {
                        return session.AccessToken;
                    }
                    Forget();
                    throw new AuthException("Your Synode session has expired. Log in to Synode again.");
                }
                var body = new Dictionary<string, object>
                {
                    { "grant_type", "refresh_token" },
                    { "client_id", Settings.ClientId },
                    { "refresh_token", session.RefreshToken }
                };
                if (!string.IsNullOrEmpty(session.OrganizationId) && !string.IsNullOrEmpty(session.WorkspaceId))
                {
                    body["organization_id"] = session.OrganizationId;
                    body["workspace_id"] = session.WorkspaceId;
                }
                Dictionary<string, object> response;
                try
                {
                    // The previous access token is sent too: the Synode account service expects it with the refresh token.
                    response = SynodeHttp.RequestJson("POST", WebUrl + TokenPath, body,
                        headers: new Dictionary<string, string> { { "Authorization", "Bearer " + session.AccessToken } },
                        timeoutSeconds: RequestTimeoutSeconds, cancel: cancel);
                }
                catch (SynodeHttpException ex)
                {
                    if (ex.Status == 400 || ex.Status == 401 || ex.Status == 403)
                    {
                        Forget();
                        throw new AuthException("Your Synode session has expired or was revoked. Log in to Synode again.");
                    }
                    if (stillValid)
                    {
                        return session.AccessToken; // temporary failure: the current token still works
                    }
                    throw Translate(ex);
                }
                SynodeSession refreshed = SessionFrom(response, session);
                Remember(refreshed);
                return refreshed.AccessToken;
            }
        }

        /// <summary>Checks the session with Synode; returns <c>{user, organization_id, workspace_id}</c>.</summary>
        public Dictionary<string, object> Me(CancellationToken cancel = default(CancellationToken))
        {
            try
            {
                return Request("GET", MePath, null, null, null, RequestTimeoutSeconds, cancel);
            }
            catch (SynodeHttpException ex)
            {
                throw Translate(ex);
            }
        }

        // -------------------------------------------------------------- upload
        /// <summary>Same normalization as the plugin API: no control characters, single spaces, at most 200 characters.</summary>
        public static string CleanAssetName(string value)
        {
            if (value == null)
            {
                return string.Empty;
            }
            string text = Whitespace.Replace(ControlCharacters.Replace(value, string.Empty), " ").Trim();
            return (text.Length > MaxAssetNameLength ? text.Substring(0, MaxAssetNameLength) : text).Trim();
        }

        /// <summary>Checks that <paramref name="path"/> is a complete glTF 2.0 binary file accepted by the Asset Library; returns its size.</summary>
        public static long CheckGlbFile(string path)
        {
            string name = System.IO.Path.GetFileName(path);
            if (!name.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
            {
                throw new SynodeException("Only .glb files can be uploaded to the Asset Library:\n" + path);
            }
            long size;
            var header = new byte[GlbHeaderBytes];
            int read = 0;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    size = stream.Length;
                    int n;
                    while (read < header.Length && (n = stream.Read(header, read, header.Length - read)) > 0)
                    {
                        read += n;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new SynodeException("Cannot read the GLB file:\n" + path + "\n\n" + ex.Message);
            }
            if (size < MinGlbBytes || read < GlbHeaderBytes)
            {
                throw new SynodeException("'" + name + "' is not a valid GLB file: the file is too small.");
            }
            if (size > MaxGlbBytes)
            {
                throw new SynodeException("'" + name + "' is " + Megabytes(size) + "; the Asset Library accepts 3D files up to 1 GB.");
            }
            uint magic = BitConverter.ToUInt32(header, 0);
            uint version = BitConverter.ToUInt32(header, 4);
            uint length = BitConverter.ToUInt32(header, 8);
            uint jsonLength = BitConverter.ToUInt32(header, 12);
            uint jsonType = BitConverter.ToUInt32(header, 16);
            if (magic != GlbMagic)
            {
                throw new SynodeException("'" + name + "' is not a GLB file (the glTF binary header is missing).");
            }
            if (version != 2)
            {
                throw new SynodeException("'" + name + "' uses glTF version " + version + "; only glTF 2.0 is supported.");
            }
            if (length != size)
            {
                throw new SynodeException(string.Format(CultureInfo.InvariantCulture,
                    "'{0}' is incomplete or corrupt: its header announces {1:N0} bytes but the file has {2:N0} bytes.", name, length, size));
            }
            if (jsonType != GlbChunkJson || jsonLength == 0 || GlbHeaderBytes + (long)jsonLength > length)
            {
                throw new SynodeException("'" + name + "' is corrupt: the glTF JSON chunk is missing.");
            }
            return size;
        }

        /// <summary>
        /// Uploads a GLB file to the Asset Library of the session's workspace. <paramref name="cancel"/> is checked
        /// before each chunk and between retries (<see cref="OperationCanceledException"/>).
        /// </summary>
        public SynodeUploadResult UploadGlb(string path, string name, ProgressCallback progress = null, CancellationToken cancel = default(CancellationToken))
        {
            long size = CheckGlbFile(path);
            string fileName = System.IO.Path.GetFileName(path);
            string assetName = CleanAssetName(name);
            if (assetName.Length == 0)
            {
                assetName = CleanAssetName(System.IO.Path.GetFileNameWithoutExtension(fileName));
            }
            if (assetName.Length == 0)
            {
                assetName = "Model";
            }
            // Only real byte counts are reported as a percentage; -1 = unknown progress (marquee).
            Action<long, string> report = (sent, message) =>
            {
                if (progress != null)
                {
                    progress(sent < 0 ? -1 : (int)Math.Min(100, sent * 100 / Math.Max(1, size)), message);
                }
            };

            cancel.ThrowIfCancellationRequested();
            report(-1, "Preparing upload...");
            Dictionary<string, object> started;
            try
            {
                started = Request("POST", UploadsPath, new Dictionary<string, object>
                {
                    { "name", assetName },
                    { "fileName", fileName },
                    { "size", size },
                    { "client", Settings.ClientId }
                }, null, null, RequestTimeoutSeconds, cancel);
            }
            catch (SynodeHttpException ex)
            {
                throw Translate(ex);
            }

            string uploadToken = SynodeHttp.GetString(started, "uploadToken");
            long chunkSize = PositiveInteger(started, "chunkSize");
            long totalChunks = PositiveInteger(started, "totalChunks");
            if (string.IsNullOrEmpty(uploadToken) || chunkSize <= 0 || chunkSize > MaxChunkBytes || totalChunks <= 0
                || totalChunks != Math.Max(1, (size + chunkSize - 1) / chunkSize))
            {
                throw new SynodeException("Synode answered the upload request in an unexpected way. Check " + SettingsHint
                    + " and that the add-in is up to date.");
            }

            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new SynodeException("Cannot read the GLB file:\n" + path + "\n\n" + ex.Message);
            }
            using (stream)
            {
                for (long index = 0; index < totalChunks; index++)
                {
                    cancel.ThrowIfCancellationRequested();
                    int expected = (int)Math.Min(chunkSize, size - index * chunkSize);
                    var data = new byte[expected];
                    int read = 0;
                    int n;
                    while (read < expected && (n = stream.Read(data, read, expected - read)) > 0)
                    {
                        read += n;
                    }
                    if (read != expected)
                    {
                        throw new SynodeException("'" + fileName + "' changed while it was being uploaded. Try again.");
                    }
                    long before = index * chunkSize;
                    bool last = index == totalChunks - 1;
                    string sending = "Uploading to Synode... (" + Megabytes(before) + " of " + Megabytes(size) + ")";
                    if (last)
                    {
                        // The last part also creates the asset on the server, so its duration is not byte progress.
                        sending = totalChunks > 1 ? "Uploading final chunk and creating asset..." : "Uploading to Synode and creating asset...";
                    }
                    report(before > 0 ? before : -1, sending);
                    Dictionary<string, object> result = UploadChunk(index, data, uploadToken, cancel);
                    long sent = index * chunkSize + expected;
                    object done;
                    if (result.TryGetValue("done", out done) && done is bool && (bool)done)
                    {
                        report(sent, "Finalizing asset...");
                        return UploadResult(result, assetName, size);
                    }
                    report(sent, "Uploading to Synode... (" + Megabytes(sent) + " of " + Megabytes(size) + ")");
                    uploadToken = SynodeHttp.GetString(result, "uploadToken");
                    if (string.IsNullOrEmpty(uploadToken))
                    {
                        throw new SynodeException("Synode did not continue the upload (no upload token was returned). Try again.");
                    }
                }
            }
            throw new SynodeException("Synode did not confirm the upload. Check the Asset Library, then try again.");
        }

        public void UploadThumbnail(string assetId, string pngPath, CancellationToken cancel = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(assetId) || !Regex.IsMatch(assetId, "^[A-Za-z0-9_-]{1,64}$"))
                throw new SynodeException("Synode returned an invalid asset ID for the thumbnail.");
            byte[] png = File.ReadAllBytes(pngPath);
            if (png.Length > 4 * 1024 * 1024)
                throw new SynodeException("The thumbnail exceeds the 4 MB upload limit.");
            try
            {
                Request("PUT", string.Format(CultureInfo.InvariantCulture, ThumbnailPathFormat, assetId),
                    null, png, null, Settings.UploadTimeoutSeconds, cancel);
            }
            catch (SynodeHttpException ex)
            {
                if (ex.Status == 404 || ex.Status == 405 || ex.Code == "not_found")
                {
                    throw new SynodeException("The Synode server at " + WebUrl + " does not support thumbnail upload "
                        + "(PUT /plugin-api/assets/{assetId}/thumbnail): " + ex.Description
                        + "\nDeploy a Synode Projects version with this route, or regenerate the thumbnail in the Asset Library.");
                }
                throw Translate(ex);
            }
        }

        /// <summary>Address of a Synode Projects page. Only app paths are accepted: no URL of a response is opened as is.</summary>
        public string PageUrl(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("/", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
                || path.IndexOf('\\') >= 0)
            {
                path = AssetLibraryPath;
            }
            var encoded = new StringBuilder();
            foreach (byte b in Encoding.UTF8.GetBytes(path))
            {
                char c = (char)b;
                bool safe = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || "/-_.~".IndexOf(c) >= 0;
                encoded.Append(safe ? c.ToString() : "%" + b.ToString("X2", CultureInfo.InvariantCulture));
            }
            return WebUrl + "/" + Settings.Locale + encoded;
        }

        // ----------------------------------------------------------- internals
        private Dictionary<string, object> UploadChunk(long index, byte[] data, string uploadToken, CancellationToken cancel)
        {
            int attempt = 0;
            while (true)
            {
                try
                {
                    return Request("PUT", string.Format(CultureInfo.InvariantCulture, ChunkPathFormat, index), null, data,
                        new Dictionary<string, string> { { UploadTokenHeader, uploadToken } }, Settings.UploadTimeoutSeconds, cancel);
                }
                catch (SynodeHttpException ex)
                {
                    if (!ex.Retryable || attempt >= RetryDelaysMs.Length)
                    {
                        throw Translate(ex);
                    }
                    Logger.Warn("Synode upload: chunk " + index + " failed (" + ex.Code + "), retrying in " + RetryDelaysMs[attempt] + " ms.");
                    cancel.WaitHandle.WaitOne(RetryDelaysMs[attempt]);
                    cancel.ThrowIfCancellationRequested();
                    attempt++;
                }
            }
        }

        private SynodeUploadResult UploadResult(Dictionary<string, object> result, string assetName, long size)
        {
            object assetValue;
            result.TryGetValue("asset", out assetValue);
            var asset = assetValue as IDictionary<string, object>;
            object id = null;
            if (asset != null)
            {
                asset.TryGetValue("_id", out id);
            }
            string name = SynodeHttp.GetString(asset, "name");
            string viewerPath = SynodeHttp.GetString(result, "viewerPath");
            return new SynodeUploadResult
            {
                AssetId = id == null ? string.Empty : Convert.ToString(id, CultureInfo.InvariantCulture),
                Name = string.IsNullOrEmpty(name) ? assetName : name,
                Size = size,
                AssetLibraryUrl = PageUrl(SynodeHttp.GetString(result, "assetLibraryPath") ?? AssetLibraryPath),
                ViewerUrl = string.IsNullOrEmpty(viewerPath) ? string.Empty : PageUrl(viewerPath)
            };
        }

        /// <summary>Authorized plugin API request (throws SynodeHttpException). A 401 is retried once with a refreshed token.</summary>
        private Dictionary<string, object> Request(string method, string path, object body, byte[] data, IDictionary<string, string> headers,
            double timeoutSeconds, CancellationToken cancel)
        {
            for (int attempt = 0; ; attempt++)
            {
                var requestHeaders = headers == null ? new Dictionary<string, string>() : new Dictionary<string, string>(headers);
                requestHeaders["Authorization"] = "Bearer " + AccessToken(attempt == 1, cancel);
                try
                {
                    return SynodeHttp.RequestJson(method, WebUrl + path, body, data, requestHeaders, timeoutSeconds, cancel);
                }
                catch (SynodeHttpException ex)
                {
                    if (ex.Status != 401 || attempt == 1)
                    {
                        throw;
                    }
                }
            }
        }

        /// <summary>User-facing error for a failed plugin API request.</summary>
        private SynodeException Translate(SynodeHttpException ex)
        {
            if (ex.Status == 401 || ex.Code == "invalid_token" || ex.Code == "workspace_required")
            {
                Forget();
                return new AuthException("Your Synode session is no longer valid. Log in to Synode again.\n\n(" + ex.Description + ")");
            }
            if (ex.Status == 0)
            {
                return new SynodeException("Cannot reach Synode Projects at " + WebUrl + ".\n\n" + ex.Description);
            }
            if (ex.Code == "invalid_response" || ex.Code == "unexpected_redirect" || ex.Code == "not_found" || ex.Status == 404 || ex.Status == 405)
            {
                return new SynodeException(ex.Description + "\n\nCheck " + SettingsHint + " (" + WebUrl
                    + "): it must be the address of Synode Projects with the plugin API (/plugin-api).");
            }
            if (ex.Code == "rate_limited")
            {
                return new SynodeException("Synode received too many requests. Wait a minute, then try again.");
            }
            return new SynodeException(ex.Description);
        }

        /// <summary>Session from a token response; values missing from the response are kept from <paramref name="baseSession"/>.</summary>
        private SynodeSession SessionFrom(Dictionary<string, object> response, SynodeSession baseSession)
        {
            string accessToken = SynodeHttp.GetString(response, "access_token");
            if (string.IsNullOrEmpty(accessToken))
            {
                throw new SynodeException("Synode did not return an access token.");
            }
            SynodeSession session = baseSession.Clone();
            session.WebUrl = WebUrl;
            session.ClientId = Settings.ClientId;
            session.AccessToken = accessToken;
            session.ExpiresAt = ExpiryFrom(response);
            string refreshToken = SynodeHttp.GetString(response, "refresh_token");
            if (!string.IsNullOrEmpty(refreshToken))
            {
                session.RefreshToken = refreshToken;
            }
            session.OrganizationId = IdOr(response, "organization_id", session.OrganizationId);
            session.WorkspaceId = IdOr(response, "workspace_id", session.WorkspaceId);
            session.OrganizationName = IdOr(response, "organization_name", session.OrganizationName);
            session.WorkspaceName = IdOr(response, "workspace_name", session.WorkspaceName);
            object userValue;
            if (response.TryGetValue("user", out userValue) && userValue is IDictionary<string, object>)
            {
                var user = (IDictionary<string, object>)userValue;
                session.UserId = IdOr(user, "id", string.Empty);
                session.UserEmail = IdOr(user, "email", string.Empty);
                session.UserName = IdOr(user, "name", string.Empty);
            }
            return session;
        }

        private static double ExpiryFrom(Dictionary<string, object> response)
        {
            double seconds = DefaultExpiresInSeconds;
            object value;
            if (response.TryGetValue("expires_in", out value) && (value is int || value is long || value is decimal || value is double))
            {
                seconds = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }
            if (double.IsNaN(seconds) || seconds < 0)
            {
                seconds = 0;
            }
            return SynodeSession.Now() + Math.Min(seconds, MaxExpiresInSeconds);
        }

        private static string IdOr(IDictionary<string, object> data, string key, string fallback)
        {
            object value;
            if (data.TryGetValue(key, out value) && (value is string || value is int || value is long))
            {
                string text = Convert.ToString(value, CultureInfo.InvariantCulture);
                if (text.Length > 0)
                {
                    return text;
                }
            }
            return fallback;
        }

        private static long PositiveInteger(Dictionary<string, object> data, string key)
        {
            object value;
            if (data.TryGetValue(key, out value) && (value is int || value is long))
            {
                long number = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                return number > 0 ? number : 0;
            }
            return 0;
        }

        private static double Remaining(SynodeSession session)
        {
            return session.ExpiresAt - SynodeSession.Now();
        }

        private static string Megabytes(long size)
        {
            return (size / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        }

        private void Remember(SynodeSession session)
        {
            lock (_sync)
            {
                _session = session;
                _loaded = true;
                try
                {
                    _store.Save(session);
                    StorageWarning = null;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.Cryptography.CryptographicException)
                {
                    Logger.Warn("The Synode session could not be saved: " + ex.Message);
                    StorageWarning = "The Synode session could not be saved on this computer (" + ex.Message
                        + "). You will have to log in again after restarting SolidWorks.";
                }
            }
        }

        /// <summary>
        /// Drops an expired / revoked session. The in-memory session is cleared first, so even if the file cannot
        /// be deleted the add-in treats the user as logged out.
        /// </summary>
        private void Forget()
        {
            lock (_sync)
            {
                _session = null;
                _loaded = true;
                try
                {
                    _store.Clear();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // best effort: the caller is already reporting an AuthException to the user
                }
            }
        }
    }
}
