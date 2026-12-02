// Print Monitor - built-in web server (HttpListener / http.sys) for the dashboard and its API.
// With Authentication=Windows, users sign in with Kerberos/NTLM and must be in AllowedGroups.
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Claims;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PrintMonitor
{
    internal sealed class WebServer
    {
        private static readonly Regex SafeFileName = new Regex(@"^[A-Za-z0-9_-]+\.(html|js|css|svg|ico|png)$", RegexOptions.CultureInvariant);
        private const string Csp = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
            "connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";

        private readonly Settings _settings;
        private readonly Reports _reports;
        private readonly Dictionary<string, string> _types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private HttpListener _listener;
        private Thread _thread;
        private volatile bool _running;
        private readonly object _sidLock = new object();
        private readonly Dictionary<string, SecurityIdentifier> _sidCache = new Dictionary<string, SecurityIdentifier>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _sidWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _deniedLogged = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public WebServer(Settings settings, Reports reports)
        {
            _settings = settings;
            _reports = reports;
            _types.Add(".html", "text/html; charset=utf-8");
            _types.Add(".js", "application/javascript; charset=utf-8");
            _types.Add(".css", "text/css; charset=utf-8");
            _types.Add(".svg", "image/svg+xml");
            _types.Add(".ico", "image/x-icon");
            _types.Add(".png", "image/png");
        }

        // May be called again after a failure: a listener that did not start is closed, never kept.
        public void Start()
        {
            HttpListener listener = new HttpListener();
            try
            {
                listener.Prefixes.Add((_settings.UseHttps ? "https" : "http") + "://+:" + _settings.Port + "/");
                listener.AuthenticationSchemes = _settings.WindowsAuth
                    ? AuthenticationSchemes.IntegratedWindowsAuthentication
                    : AuthenticationSchemes.Anonymous;
                listener.IgnoreWriteExceptions = true;
                listener.Start();
            }
            catch (Exception ex)
            {
                try { listener.Close(); } catch { }
                HttpListenerException hle = ex as HttpListenerException;
                if (hle != null && hle.ErrorCode == 5)
                    throw new InvalidOperationException("Access denied opening port " + _settings.Port +
                        ". Run as Administrator (console mode) or as the installed service.", ex);
                if (hle != null && (hle.ErrorCode == 183 || hle.ErrorCode == 32))
                    throw new InvalidOperationException("Port " + _settings.Port +
                        " is already in use. Change Port in PrintMonitor.ini.", ex);
                throw;
            }
            _listener = listener;
            _running = true;
            _thread = new Thread(Loop);
            _thread.IsBackground = true;
            _thread.Name = "web";
            _thread.Start();
            Log.Info("Dashboard available at " + _settings.DashboardUrl() + " (" +
                (_settings.WindowsAuth ? "Windows sign-in; allowed: " + string.Join(", ", _settings.AllowedGroups) : "NO sign-in") + ").");
            if (!_settings.WindowsAuth) Log.Warn("Authentication=None: anyone who can reach this port can see print history.");
        }

        public void Stop()
        {
            _running = false;
            try { if (_listener != null) _listener.Close(); } catch { }
        }

        private void Loop()
        {
            while (_running)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = _listener.GetContext();
                }
                catch (HttpListenerException)
                {
                    if (!_running) return;
                    Thread.Sleep(100);
                    continue;
                }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }
                ThreadPool.QueueUserWorkItem(Handle, ctx);
            }
        }

        private void Handle(object state)
        {
            HttpListenerContext ctx = (HttpListenerContext)state;
            HttpListenerResponse res = ctx.Response;
            string path = "";
            try
            {
                path = ctx.Request.Url.AbsolutePath;
                res.AddHeader("X-Content-Type-Options", "nosniff");
                res.AddHeader("X-Frame-Options", "DENY");
                res.AddHeader("Referrer-Policy", "no-referrer");
                res.AddHeader("Content-Security-Policy", Csp);

                string userName;
                if (!Authorize(ctx, out userName)) return;

                if (ctx.Request.HttpMethod != "GET")
                {
                    Send(res, 405, "text/plain; charset=utf-8", "Method not allowed.");
                    return;
                }

                if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                    HandleApi(ctx, path.Substring(5).ToLowerInvariant(), userName);
                else
                    ServeStatic(res, path);
            }
            catch (HttpListenerException)
            {
                // The browser closed the connection.
            }
            catch (Exception ex)
            {
                Log.Error("Request failed: " + path, ex);
                try { Send(res, 500, "application/json; charset=utf-8", "{\"error\":\"Internal error. See the service log.\"}"); }
                catch { }
            }
            finally
            {
                try { res.Close(); } catch { }
            }
        }

        private bool Authorize(HttpListenerContext ctx, out string userName)
        {
            userName = "";
            if (!_settings.WindowsAuth) return true;

            IPrincipal user = ctx.User;
            if (user == null || user.Identity == null || !user.Identity.IsAuthenticated)
            {
                Send(ctx.Response, 401, "text/plain; charset=utf-8", "Windows sign-in is required.");
                return false;
            }
            userName = user.Identity.Name;
            if (IsAllowed(user)) return true;

            // An open dashboard tab makes several requests a minute; log each denied account once an hour.
            // This limits the log FILE. Log's own hourly limit only covers the Application log, so both are needed.
            bool logIt;
            DateTime now = DateTime.UtcNow;
            lock (_sidLock)
            {
                DateTime last;
                logIt = !_deniedLogged.TryGetValue(userName, out last) || (now - last).TotalHours >= 1;
                if (logIt) _deniedLogged[userName] = now;
            }
            if (logIt)
                Log.Warn("Dashboard access denied for " + userName + " (not in AllowedGroups: " + string.Join(", ", _settings.AllowedGroups) + ").", EventIds.AccessDenied);
            Send(ctx.Response, 403, "text/html; charset=utf-8",
                "<!doctype html><meta charset=\"utf-8\"><title>Access denied</title>" +
                "<p>Your account (" + WebUtilityEncode(userName) +
                ") is not allowed to view the Print Monitor dashboard. Ask IT to add you to an allowed group.</p>");
            return false;
        }

        // AllowedGroups means group MEMBERSHIP. WindowsPrincipal.IsInRole is not enough for that: it ignores
        // "deny-only" groups, and UAC turns BUILTIN\Administrators into a deny-only group whenever an admin's
        // token is filtered: a browser on the server itself (not "Run as administrator"), or a local account
        // signing in over the network. Those admins were refused. This check reads every SID in the token,
        // deny-only ones included, so anyone in the Administrators group gets in.
        private bool IsAllowed(IPrincipal user)
        {
            WindowsIdentity wi = user.Identity as WindowsIdentity;
            HashSet<string> tokenSids = null;
            if (wi != null)
            {
                try { tokenSids = TokenSids(wi); }
                catch (Exception ex) { Log.Warn("Could not read the group list of " + user.Identity.Name + ": " + ex.Message); }
            }

            foreach (string entry in _settings.AllowedGroups)
            {
                if (entry == "*") return true;
                if (string.Equals(user.Identity.Name, entry, StringComparison.OrdinalIgnoreCase)) return true;

                SecurityIdentifier sid = ResolveEntry(entry);
                if (sid == null) continue;
                if (tokenSids != null)
                {
                    if (tokenSids.Contains(sid.Value)) return true;
                }
                else
                {
                    // Fallback if the token could not be read: enabled groups only.
                    WindowsPrincipal wp = user as WindowsPrincipal;
                    try { if (wp != null ? wp.IsInRole(sid) : user.IsInRole(entry)) return true; }
                    catch (Exception ex) { Log.Warn("Could not check AllowedGroups entry '" + entry + "': " + ex.Message); }
                }
            }
            return false;
        }

        // The user's own SID plus every group SID in the token: enabled groups and deny-only groups.
        private static HashSet<string> TokenSids(WindowsIdentity wi)
        {
            HashSet<string> sids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (wi.User != null) sids.Add(wi.User.Value);
            foreach (Claim c in wi.Claims)
            {
                if (c.Type == ClaimTypes.GroupSid || c.Type == ClaimTypes.DenyOnlySid) sids.Add(c.Value);
            }
            return sids;
        }

        // Turns an AllowedGroups entry (DOMAIN\Group, BUILTIN\Administrators, a user name or a SID) into a SID.
        // Successful lookups are cached until the service restarts (settings changes need a restart anyway).
        // An entry that can't be resolved yet (for example, the domain is unreachable at boot) is retried on the
        // next request and logged once.
        private SecurityIdentifier ResolveEntry(string entry)
        {
            SecurityIdentifier sid;
            lock (_sidLock)
            {
                if (_sidCache.TryGetValue(entry, out sid)) return sid;
            }
            try
            {
                if (entry.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) sid = new SecurityIdentifier(entry);
                else sid = (SecurityIdentifier)new NTAccount(entry).Translate(typeof(SecurityIdentifier));
            }
            catch (Exception ex)
            {
                bool first;
                lock (_sidLock) first = _sidWarned.Add(entry);
                if (first) Log.Warn("AllowedGroups entry '" + entry + "' could not be found (" + ex.Message + "). It is skipped until it can be.");
                return null;
            }
            lock (_sidLock)
            {
                _sidCache[entry] = sid;
                _sidWarned.Remove(entry);
            }
            return sid;
        }

        private void HandleApi(HttpListenerContext ctx, string route, string userName)
        {
            HttpListenerResponse res = ctx.Response;
            res.AddHeader("Cache-Control", "no-store");
            NameValueCollection qs = ParseQuery(ctx.Request.RawUrl);
            ReportQuery q = ReportQuery.Parse(qs);
            string json;
            switch (route)
            {
                case "status":
                    json = _reports.Status(userName);
                    break;
                case "dashboard":
                    json = _reports.Dashboard(q);
                    break;
                case "jobs":
                    json = _reports.Jobs(q, Limit(qs["limit"], 200, 5000));
                    break;
                case "export.csv":
                    res.StatusCode = 200;
                    res.ContentType = "text/csv; charset=utf-8";
                    res.AddHeader("Content-Disposition", "attachment; filename=\"print-jobs-" +
                        q.FromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-to-" + q.ToDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".csv\"");
                    res.SendChunked = true;
                    _reports.WriteCsv(q, res.OutputStream);
                    return;
                default:
                    Send(res, 404, "application/json; charset=utf-8", "{\"error\":\"Not found\"}");
                    return;
            }
            Send(res, 200, "application/json; charset=utf-8", json);
        }

        private void ServeStatic(HttpListenerResponse res, string path)
        {
            string name = path == "/" ? "index.html" : path.TrimStart('/');
            string file = SafeFileName.IsMatch(name) ? Path.Combine(_settings.WebRoot, name) : null;
            if (file == null || !File.Exists(file))
            {
                Send(res, 404, "text/plain; charset=utf-8", "Not found.");
                return;
            }
            string type;
            if (!_types.TryGetValue(Path.GetExtension(name), out type)) type = "application/octet-stream";
            res.AddHeader("Cache-Control", "no-cache");
            Send(res, 200, type, File.ReadAllBytes(file));
        }

        // HttpListenerRequest.QueryString decodes with the system ANSI code page; browsers send UTF-8.
        private static NameValueCollection ParseQuery(string rawUrl)
        {
            NameValueCollection result = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
            int q = rawUrl == null ? -1 : rawUrl.IndexOf('?');
            if (q < 0) return result;
            foreach (string pair in rawUrl.Substring(q + 1).Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                string key = WebUtility.UrlDecode(eq < 0 ? pair : pair.Substring(0, eq));
                string value = eq < 0 ? "" : WebUtility.UrlDecode(pair.Substring(eq + 1));
                result[key] = value;
            }
            return result;
        }

        private static int Limit(string value, int fallback, int max)
        {
            int n;
            if (!int.TryParse(value, out n) || n < 1) return fallback;
            return n > max ? max : n;
        }

        private static void Send(HttpListenerResponse res, int status, string contentType, string body)
        {
            Send(res, status, contentType, Encoding.UTF8.GetBytes(body));
        }

        private static void Send(HttpListenerResponse res, int status, string contentType, byte[] body)
        {
            res.StatusCode = status;
            res.ContentType = contentType;
            res.ContentLength64 = body.Length;
            res.OutputStream.Write(body, 0, body.Length);
        }

        private static string WebUtilityEncode(string s)
        {
            return WebUtility.HtmlEncode(s ?? "");
        }
    }
}
