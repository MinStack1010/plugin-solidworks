using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PluginSynode.Synode
{
    /// <summary>Saved Synode session of the add-in (tokens, user, workspace). The password is never known.</summary>
    public sealed class SynodeSession
    {
        public string WebUrl { get; set; }

        public string ClientId { get; set; }

        public string AccessToken { get; set; }

        public string RefreshToken { get; set; }

        /// <summary>Expiry of the access token, Unix time in seconds.</summary>
        public double ExpiresAt { get; set; }

        public string OrganizationId { get; set; }

        public string WorkspaceId { get; set; }

        public string OrganizationName { get; set; }

        public string WorkspaceName { get; set; }

        public string UserId { get; set; }

        public string UserEmail { get; set; }

        public string UserName { get; set; }

        public SynodeSession Clone()
        {
            return (SynodeSession)MemberwiseClone();
        }

        public static double Now()
        {
            return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        internal Dictionary<string, object> ToDictionary()
        {
            return new Dictionary<string, object>
            {
                { "version", TokenStore.SessionVersion },
                { "web_url", WebUrl },
                { "client_id", ClientId },
                { "access_token", AccessToken },
                { "refresh_token", RefreshToken },
                { "expires_at", ExpiresAt },
                { "organization_id", OrganizationId },
                { "workspace_id", WorkspaceId },
                { "organization_name", OrganizationName },
                { "workspace_name", WorkspaceName },
                { "user", new Dictionary<string, object> { { "id", UserId }, { "email", UserEmail }, { "name", UserName } } }
            };
        }

        internal static SynodeSession FromDictionary(IDictionary<string, object> data)
        {
            object version;
            if (data == null || !data.TryGetValue("version", out version) || !(version is int) || (int)version != TokenStore.SessionVersion)
            {
                return null;
            }
            var session = new SynodeSession
            {
                WebUrl = SynodeHttp.GetString(data, "web_url"),
                ClientId = SynodeHttp.GetString(data, "client_id"),
                AccessToken = SynodeHttp.GetString(data, "access_token"),
                RefreshToken = SynodeHttp.GetString(data, "refresh_token"),
                OrganizationId = SynodeHttp.GetString(data, "organization_id"),
                WorkspaceId = SynodeHttp.GetString(data, "workspace_id"),
                OrganizationName = SynodeHttp.GetString(data, "organization_name"),
                WorkspaceName = SynodeHttp.GetString(data, "workspace_name")
            };
            object expires;
            if (data.TryGetValue("expires_at", out expires) && (expires is int || expires is long || expires is decimal || expires is double))
            {
                session.ExpiresAt = Convert.ToDouble(expires, CultureInfo.InvariantCulture);
            }
            object user;
            if (data.TryGetValue("user", out user))
            {
                var userData = user as IDictionary<string, object>;
                session.UserId = SynodeHttp.GetString(userData, "id");
                session.UserEmail = SynodeHttp.GetString(userData, "email");
                session.UserName = SynodeHttp.GetString(userData, "name");
            }
            return string.IsNullOrEmpty(session.AccessToken) ? null : session;
        }
    }

    /// <summary>
    /// Stores the session encrypted with DPAPI for the current Windows user in
    /// %APPDATA%\SynodeExporter\SolidWorks\session.bin (outside the add-in folder, so reinstalling keeps it;
    /// it cannot be decrypted by another user or computer). Writes are atomic (temporary file + replace).
    /// </summary>
    public sealed class TokenStore
    {
        public const int SessionVersion = 1;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SynodeExporter.SolidWorks.session.v1");

        public TokenStore() : this(DefaultPath)
        {
        }

        public TokenStore(string path)
        {
            Path = path;
        }

        public static string DefaultPath
        {
            get
            {
                return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "SynodeExporter", "SolidWorks", "session.bin");
            }
        }

        public string Path { get; private set; }

        /// <summary>Returns the saved session, or null if there is none or it cannot be read (e.g. copied from another user).</summary>
        public SynodeSession Load()
        {
            byte[] data;
            try
            {
                if (!File.Exists(Path))
                {
                    return null;
                }
                data = File.ReadAllBytes(Path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
            try
            {
                byte[] json = ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
                return SynodeSession.FromDictionary(SynodeHttp.ParseObject(new UTF8Encoding(false, true).GetString(json)));
            }
            catch (Exception ex) when (ex is CryptographicException || ex is ArgumentException)
            {
                return null;
            }
        }

        public void Save(SynodeSession session)
        {
            byte[] json = Encoding.UTF8.GetBytes(SynodeHttp.ToJson(session.ToDictionary()));
            byte[] data = ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser);
            string folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
            Directory.CreateDirectory(folder);
            string temp = System.IO.Path.Combine(folder, ".session-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(temp, data);
                if (File.Exists(Path))
                {
                    File.Replace(temp, Path, null, true);
                }
                else
                {
                    File.Move(temp, Path);
                }
                temp = null;
            }
            finally
            {
                if (temp != null)
                {
                    try
                    {
                        File.Delete(temp);
                    }
                    catch (Exception)
                    {
                        // best effort
                    }
                }
            }
        }

        public void Clear()
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }
    }
}
