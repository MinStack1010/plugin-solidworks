using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace PluginSynode.Synode
{
    /// <summary>
    /// Synode connection settings (same keys and validation as config.json of the Autodesk Fusion add-in).
    /// Read from the optional JSON file %LOCALAPPDATA%\SynodeExporter\SolidWorks\settings.json, or settings.json
    /// next to the add-in DLL; a missing file yields the defaults.
    /// </summary>
    public sealed class SynodeSettings
    {
        public const string FileName = "settings.json";
        public const string DefaultWebUrl = "https://synode-plugin-test-dot-synode-rc.nn.r.appspot.com";
        public const string DefaultClientId = "synode-solidworks";
        public const string DefaultLocale = "en";

        private static readonly Regex ClientIdPattern = new Regex("^[A-Za-z0-9._-]{1,64}$");
        private static readonly Regex LocalePattern = new Regex("^[a-z]{2}$");
        private static readonly string[] LoopbackHosts = { "localhost", "127.0.0.1", "[::1]", "::1" };

        public SynodeSettings()
        {
            WebUrl = DefaultWebUrl;
            ClientId = DefaultClientId;
            Locale = DefaultLocale;
            AuthTimeoutSeconds = 300;
            UploadTimeoutSeconds = 120;
            UploadThumbnail = false;
        }

        /// <summary>Base address of Synode Projects, without a trailing slash.</summary>
        public string WebUrl { get; private set; }

        public string ClientId { get; private set; }

        public string Locale { get; private set; }

        public double AuthTimeoutSeconds { get; private set; }

        public double UploadTimeoutSeconds { get; private set; }

        /// <summary>
        /// Capture the viewport and send it with PUT /plugin-api/assets/{id}/thumbnail after the GLB upload.
        /// Off by default (like the Fusion add-in): Synode Projects generates the thumbnail when the asset is first opened.
        /// </summary>
        public bool UploadThumbnail { get; private set; }

        /// <summary>File the settings were read from (null = defaults).</summary>
        public string SourcePath { get; private set; }

        /// <summary>Identity of the configuration: a client is recreated when it changes.</summary>
        public string Key
        {
            get
            {
                return string.Join("|", WebUrl, ClientId, Locale,
                    AuthTimeoutSeconds.ToString("R", CultureInfo.InvariantCulture),
                    UploadTimeoutSeconds.ToString("R", CultureInfo.InvariantCulture));
            }
        }

        /// <summary>Candidate settings files, in priority order.</summary>
        public static IList<string> CandidatePaths()
        {
            var paths = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SynodeExporter", "SolidWorks", FileName)
            };
            try
            {
                string dir = Path.GetDirectoryName(typeof(SynodeSettings).Assembly.Location);
                if (!string.IsNullOrEmpty(dir))
                {
                    paths.Add(Path.Combine(dir, FileName));
                }
            }
            catch (Exception)
            {
                // Location is only an optional fallback.
            }
            return paths;
        }

        /// <summary>Loads the first existing settings file (re-read for every command), or the defaults.</summary>
        public static SynodeSettings Load()
        {
            foreach (string path in CandidatePaths())
            {
                if (File.Exists(path))
                {
                    return LoadFile(path);
                }
            }
            return new SynodeSettings();
        }

        public static SynodeSettings LoadFile(string path)
        {
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new SynodeException("Cannot read the Synode settings file:\n" + path + "\n\n" + ex.Message);
            }
            try
            {
                SynodeSettings settings = Parse(text);
                settings.SourcePath = path;
                return settings;
            }
            catch (SynodeException ex)
            {
                throw new SynodeException(ex.Message + "\n\nSettings file: " + path);
            }
        }

        public static SynodeSettings Parse(string json)
        {
            object parsed;
            try
            {
                parsed = new JavaScriptSerializer().DeserializeObject(json ?? string.Empty);
            }
            catch (ArgumentException ex)
            {
                throw new SynodeException("settings.json is not valid JSON: " + ex.Message);
            }
            var data = parsed as IDictionary<string, object>;
            if (data == null)
            {
                throw new SynodeException("settings.json must contain a JSON object.");
            }
            var settings = new SynodeSettings();
            settings.WebUrl = ParseWebUrl(Text(data, "synode_web_url", settings.WebUrl));
            settings.ClientId = Pattern(data, "synode_client_id", settings.ClientId, ClientIdPattern,
                "1-64 letters, digits, '.', '_' or '-'");
            settings.Locale = Pattern(data, "synode_locale", settings.Locale, LocalePattern,
                "a two-letter language code of Synode Projects (en, fr, nl, de, es, se, fi, it)");
            settings.AuthTimeoutSeconds = Number(data, "auth_timeout_seconds", settings.AuthTimeoutSeconds);
            settings.UploadTimeoutSeconds = Number(data, "upload_timeout_seconds", settings.UploadTimeoutSeconds);
            settings.UploadThumbnail = Flag(data, "upload_thumbnail", settings.UploadThumbnail);
            return settings;
        }

        public static bool IsLoopbackHost(string host)
        {
            return Array.IndexOf(LoopbackHosts, (host ?? string.Empty).ToLowerInvariant()) >= 0;
        }

        private static string Text(IDictionary<string, object> data, string key, string fallback)
        {
            object value;
            if (!data.TryGetValue(key, out value))
            {
                return fallback;
            }
            var text = value as string;
            if (text == null)
            {
                throw new SynodeException("settings.json: '" + key + "' must be a string.");
            }
            return text;
        }

        private static string Pattern(IDictionary<string, object> data, string key, string fallback, Regex pattern, string description)
        {
            string value = Text(data, key, fallback).Trim();
            if (!pattern.IsMatch(value))
            {
                throw new SynodeException("settings.json: '" + key + "' must be " + description + ".");
            }
            return value;
        }

        private static bool Flag(IDictionary<string, object> data, string key, bool fallback)
        {
            object value;
            if (!data.TryGetValue(key, out value))
            {
                return fallback;
            }
            if (!(value is bool))
            {
                throw new SynodeException("settings.json: '" + key + "' must be true or false.");
            }
            return (bool)value;
        }

        private static double Number(IDictionary<string, object> data, string key, double fallback)
        {
            object value;
            if (!data.TryGetValue(key, out value))
            {
                return fallback;
            }
            double number = 0;
            bool ok = value is int || value is long || value is decimal || value is double;
            if (ok)
            {
                number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }
            if (!ok || double.IsNaN(number) || double.IsInfinity(number) || number <= 0)
            {
                throw new SynodeException("settings.json: '" + key + "' must be a positive number.");
            }
            return number;
        }

        /// <summary>Tokens are only sent over https, or over http to this computer (development).</summary>
        private static string ParseWebUrl(string value)
        {
            const string key = "synode_web_url";
            value = (value ?? string.Empty).Trim().TrimEnd('/');
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrEmpty(uri.Host))
            {
                throw new SynodeException("settings.json: '" + key + "' must be the address of Synode Projects, e.g. https://synode.example.com.");
            }
            if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo)
                || value.IndexOf('?') >= 0 || value.IndexOf('#') >= 0)
            {
                throw new SynodeException("settings.json: '" + key + "' must not contain a query string, a fragment or credentials.");
            }
            if (uri.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(uri.Host))
            {
                throw new SynodeException("settings.json: '" + key + "' must use https:// (http:// is only allowed for localhost).");
            }
            return value;
        }
    }
}
