using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Web;

namespace SourceGit.Models
{
    public partial class Remote
    {
        [GeneratedRegex(@"^https?://[^/]+/.+[^/\.]$")]
        private static partial Regex REG_HTTPS();

        [GeneratedRegex(@"^git://[^/]+/.+[^/\.]$")]
        private static partial Regex REG_GIT();

        [GeneratedRegex(@"^[\w\-]+@[\w\.\-]+(\:[0-9]+)?:(/?[\w~%][\w\-\./~%]*)?[a-zA-Z0-9](\.git)?$")]
        private static partial Regex REG_SSH1();

        [GeneratedRegex(@"^ssh://([\w\-]+@)?[\w\.\-]+(\:[0-9]+)?/([\w~%][\w\-\./~%]*)?[a-zA-Z0-9](\.git)?$")]
        private static partial Regex REG_SSH2();

        [GeneratedRegex(@"^git\s+clone\s+")]
        private static partial Regex REG_GIT_CLONE();

        [GeneratedRegex(@"^[\w\-\.]+@([\w\.\-]+):/?([\w\.\-/~%]+/[\w\-\.%]+?)(\.git)?/?$")]
        private static partial Regex REG_TO_VISIT_URL_CAPTURE_SCP();

        [GeneratedRegex(@"^ssh://([\w\-\.]+@)?([\w\.\-]+)(\:[0-9]+)?/([\w\.\-/~%]+/[\w\-\.%]+?)(\.git)?/?$")]
        private static partial Regex REG_TO_VISIT_URL_CAPTURE_SSH();

        private static readonly Regex[] URL_FORMATS = [
            REG_HTTPS(),
            REG_GIT(),
            REG_SSH1(),
            REG_SSH2(),
        ];

        public string Name { get; set; }
        public string URL { get; set; }
        public string PushURL { get; set; }
        public string PrivateSSHKey { get; set; }
        public bool DisableAutoFetch { get; set; }

        public static bool IsSSH(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            if (REG_SSH1().IsMatch(url))
                return true;

            return REG_SSH2().IsMatch(url);
        }

        public static bool IsValidURL(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            return IsRemoteURL(url) ||
                url.StartsWith("file://", StringComparison.Ordinal) ||
                url.StartsWith("./", StringComparison.Ordinal) ||
                url.StartsWith("../", StringComparison.Ordinal) ||
                Directory.Exists(url);
        }

        /// <summary>
        ///     Finds the remote URL in a text copied from a hosting platform: either the URL itself or a `git clone` command.
        /// </summary>
        public static bool TryParseCloneURL(string text, out string url)
        {
            url = null;

            if (string.IsNullOrWhiteSpace(text))
                return false;

            var trimmed = text.Trim();
            var command = REG_GIT_CLONE().Match(trimmed);
            if (!command.Success)
            {
                if (trimmed.AsSpan().IndexOfAny(" \t\r\n") >= 0 || !IsRemoteURL(trimmed))
                    return false;

                url = trimmed;
                return true;
            }

            var args = trimmed.Substring(command.Length).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            foreach (var arg in args)
            {
                var unquoted = arg.Trim('"', '\'');
                if (IsRemoteURL(unquoted))
                {
                    url = unquoted;
                    return true;
                }
            }

            return false;
        }

        public bool TryGetVisitURL(out string url)
        {
            url = null;

            if (URL.StartsWith("http://", StringComparison.Ordinal) || URL.StartsWith("https://", StringComparison.Ordinal))
            {
                var trimmed = URL.EndsWith(".git", StringComparison.Ordinal) ? URL.Substring(0, URL.Length - 4) : URL;
                var uri = new Uri(trimmed);
                if (uri.Port != 80 && uri.Port != 443)
                    url = $"{uri.Scheme}://{uri.Host}:{uri.Port}{uri.AbsolutePath}";
                else
                    url = $"{uri.Scheme}://{uri.Host}{uri.AbsolutePath}";
                return true;
            }

            if (!TryParseSSH(URL, out var host, out var path))
                return false;

            // Bitbucket Cloud serves SSH from `ssh.bitbucket.org`, but its web pages live on `bitbucket.org`.
            if (host.Equals("ssh.bitbucket.org", StringComparison.Ordinal))
                host = "bitbucket.org";

            // Azure DevOps uses a different path layout for SSH remotes.
            //   git@ssh.dev.azure.com:v3/{org}/{project}/{repo} => https://dev.azure.com/{org}/{project}/_git/{repo}
            //   {org}@vs-ssh.visualstudio.com:v3/{org}/{project}/{repo} => https://{org}.visualstudio.com/{project}/_git/{repo}
            if (path.StartsWith("v3/", StringComparison.Ordinal))
            {
                var parts = path.Split('/');
                if (parts.Length == 4)
                {
                    if (host.Equals("ssh.dev.azure.com", StringComparison.Ordinal))
                    {
                        url = $"https://dev.azure.com/{parts[1]}/{parts[2]}/_git/{parts[3]}";
                        return true;
                    }

                    if (host.Equals("vs-ssh.visualstudio.com", StringComparison.Ordinal))
                    {
                        url = $"https://{parts[1]}.visualstudio.com/{parts[2]}/_git/{parts[3]}";
                        return true;
                    }
                }
            }

            var supportHTTPS = HTTPSValidator.IsWellKnownHost(host) || HTTPSValidator.IsSupported(host);
            var scheme = supportHTTPS ? "https" : "http";
            url = $"{scheme}://{host}/{path}";
            return true;
        }

        public bool TryGetCreatePullRequestURL(out string url, string mergeBranch)
        {
            url = null;

            if (!TryGetVisitURL(out var baseURL))
                return false;

            var uri = new Uri(baseURL);
            var host = uri.Host;
            var encodedBranch = HttpUtility.UrlEncode(mergeBranch);

            if (host.Contains("github.com", StringComparison.Ordinal))
            {
                url = $"{baseURL}/compare/{encodedBranch}?expand=1";
                return true;
            }

            if (host.Contains("gitlab", StringComparison.Ordinal))
            {
                url = $"{baseURL}/-/merge_requests/new?merge_request%5Bsource_branch%5D={encodedBranch}";
                return true;
            }

            if (host.Equals("gitee.com", StringComparison.Ordinal))
            {
                url = $"{baseURL}/pulls/new?source={encodedBranch}";
                return true;
            }

            if (host.Equals("bitbucket.org", StringComparison.Ordinal))
            {
                url = $"{baseURL}/pull-requests/new?source={encodedBranch}";
                return true;
            }

            if (host.Equals("gitea.org", StringComparison.Ordinal))
            {
                url = $"{baseURL}/compare/{encodedBranch}";
                return true;
            }

            if (host.Contains("azure.com", StringComparison.Ordinal) ||
                host.Contains("visualstudio.com", StringComparison.Ordinal))
            {
                url = $"{baseURL}/pullrequestcreate?sourceRef={encodedBranch}";
                return true;
            }

            return false;
        }

        public static bool TryGetSSHHost(string url, out string host)
        {
            return TryParseSSH(url, out host, out _);
        }

        private static bool TryParseSSH(string url, out string host, out string path)
        {
            host = null;
            path = null;

            if (string.IsNullOrEmpty(url))
                return false;

            // NOTE: The port of SSH remotes is not used, since the port of web page is unknown.
            var match = REG_TO_VISIT_URL_CAPTURE_SSH().Match(url);
            if (match.Success)
            {
                host = match.Groups[2].Value;
                path = match.Groups[4].Value;
                return true;
            }

            match = REG_TO_VISIT_URL_CAPTURE_SCP().Match(url);
            if (match.Success)
            {
                host = match.Groups[1].Value;
                path = match.Groups[2].Value;
                return true;
            }

            return false;
        }

        /// <summary>
        ///     Builds the URL to create a pull request on this remote that merges `sourceBranch` into `targetBranch`.
        ///     When `sourceRemote` is another remote (e.g. a fork), only GitHub is supported.
        /// </summary>
        public bool TryGetCreatePullRequestURL(out string url, string sourceBranch, string targetBranch, Remote sourceRemote)
        {
            url = null;

            if (!TryGetVisitURL(out var baseURL))
                return false;

            var host = new Uri(baseURL).Host;
            var source = HttpUtility.UrlEncode(sourceBranch);
            var target = HttpUtility.UrlEncode(targetBranch);

            if (sourceRemote != null && sourceRemote != this)
            {
                if (!host.Contains("github.com", StringComparison.Ordinal) || !sourceRemote.TryGetVisitURL(out var sourceURL))
                    return false;

                var sourceURI = new Uri(sourceURL);
                if (!sourceURI.Host.Equals(host, StringComparison.Ordinal))
                    return false;

                var segments = sourceURI.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length < 2)
                    return false;

                url = $"{baseURL}/compare/{target}...{HttpUtility.UrlEncode(segments[0])}:{HttpUtility.UrlEncode(segments[1])}:{source}?expand=1";
                return true;
            }

            if (host.Contains("github.com", StringComparison.Ordinal))
            {
                url = $"{baseURL}/compare/{target}...{source}?expand=1";
                return true;
            }

            if (host.Contains("gitlab", StringComparison.Ordinal))
            {
                url = $"{baseURL}/-/merge_requests/new?merge_request%5Bsource_branch%5D={source}&merge_request%5Btarget_branch%5D={target}";
                return true;
            }

            if (host.Equals("gitee.com", StringComparison.Ordinal))
            {
                url = $"{baseURL}/pulls/new?source={source}&target={target}";
                return true;
            }

            if (host.Equals("bitbucket.org", StringComparison.Ordinal))
            {
                url = $"{baseURL}/pull-requests/new?source={source}&dest={target}";
                return true;
            }

            if (host.Equals("gitea.org", StringComparison.Ordinal))
            {
                url = $"{baseURL}/compare/{target}...{source}";
                return true;
            }

            if (host.Contains("azure.com", StringComparison.Ordinal) ||
                host.Contains("visualstudio.com", StringComparison.Ordinal))
            {
                url = $"{baseURL}/pullrequestcreate?sourceRef={source}&targetRef={target}";
                return true;
            }

            return false;
        }

        private static bool IsRemoteURL(string text)
        {
            foreach (var fmt in URL_FORMATS)
            {
                if (fmt.IsMatch(text))
                    return true;
            }

            return false;
        }
    }
}
