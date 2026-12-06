using CommunityToolkit.Mvvm.ComponentModel;
using NeeView.Properties;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NeeView
{
    /// <summary>
    /// バージョンチェッカー
    /// </summary>
    public partial class VersionChecker : ObservableObject
    {
        // 更新の確認先になるリポジトリ。フォーク元ではなく HDR 版のリポジトリを見る
        private const string GitHubRepository = "airosB/NeeViewHDR";

        private volatile bool _isChecking = false;
        private volatile bool _isChecked = false;
        private string _latestVersionUrl = $"https://github.com/{GitHubRepository}/releases";
        private bool _isExistNewVersion;
        private string? _message;


        public VersionChecker()
        {
            var checkVersion = Environment.CheckVersion;
            CurrentVersion = new ReleaseVersion(checkVersion.MajorVersion, checkVersion.MinorVersion, Environment.HdrRevision);
            LatestVersion = ReleaseVersion.Zero;
        }

        public bool IsEnabled => Config.Current.System.IsNetworkEnabled && !Environment.IsAppxPackage && !Environment.IsAlphaRelease && !Environment.IsBetaRelease;

        public ReleaseVersion CurrentVersion { get; set; }
        public ReleaseVersion LatestVersion { get; set; }

        public string LatestVersionUrl
        {
            get { return _latestVersionUrl; }
            set { SetProperty(ref _latestVersionUrl, value); }
        }

        public bool IsExistNewVersion
        {
            get { return _isExistNewVersion; }
            set { SetProperty(ref _isExistNewVersion, value); }
        }

        public string? Message
        {
            get { return _message; }
            set { _message = value; OnPropertyChanged(); }
        }


        public void CheckStart()
        {
            if (_isChecked || _isChecking) return;

            if (IsEnabled)
            {
                // チェック開始
                LatestVersion = ReleaseVersion.Zero;
                Message = TextResources.GetString("VersionChecker.Message.Checking");
                Task.Run(async () => await CheckVersionAsync(CancellationToken.None));
            }
        }

        private async Task CheckVersionAsync(CancellationToken token)
        {
            _isChecking = true;

            try
            {
                var release = await GetLatestReleaseAsync(token);
                var latestVersion = release is not null ? ReleaseVersion.Parse(release.TagName) : null;
                if (release is not null && latestVersion is not null)
                {
                    LatestVersion = latestVersion;
                    LatestVersionUrl = release.HtmlUrl;

                    Debug.WriteLine($"Current: {CurrentVersion}, Latest: {LatestVersion}");

                    if (LatestVersion == CurrentVersion)
                    {
                        Message = TextResources.GetString("VersionChecker.Message.Latest");
                    }
                    else if (LatestVersion.CompareTo(CurrentVersion) < 0)
                    {
                        Message = TextResources.GetString("VersionChecker.Message.Unknown");
                    }
                    else
                    {
                        Message = TextResources.GetString("VersionChecker.Message.New");
                        IsExistNewVersion = true;
                    }
                }
                else
                {
                    Message = TextResources.GetString("VersionChecker.Message.Failed");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex.Message);
                Message = TextResources.GetString("VersionChecker.Message.Failed");
            }
            finally
            {
                _isChecked = true;
                _isChecking = false;
            }
        }

        private static async Task<GitHubRelease?> GetLatestReleaseAsync(CancellationToken token)
        {
            using var client = new HttpClient();

            client.DefaultRequestHeaders.UserAgent.ParseAdd("NeeView");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

            var requestUrl = $"https://api.github.com/repos/{GitHubRepository}/releases/latest";

            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, };
            var response = await client.GetFromJsonAsync<GitHubRelease>(requestUrl, options, token);
            return response;
        }


        public class GitHubRelease
        {
            public string TagName { get; set; } = "";
            public string Name { get; set; } = "";
            public string Body { get; set; } = "";
            public string HtmlUrl { get; set; } = "";
        }


        /// <summary>
        /// 更新の確認に使うバージョン
        /// </summary>
        /// <remarks>
        /// 本家の番号 (Major.Minor) を先に比べ、同じなら HDR 版の改訂番号で比べる。
        /// タグ 46.3-hdr.1 は (46, 3, 1)、hdr の付かないタグ 46.3 は (46, 3, 0) になる
        /// </remarks>
        public partial record class ReleaseVersion(int Major, int Minor, int HdrRevision) : IComparable<ReleaseVersion>
        {
            public static ReleaseVersion Zero { get; } = new(0, 0, 0);

            [GeneratedRegex(@"^v?(?<major>\d+)\.(?<minor>\d+)(?:-hdr\.(?<hdr>\d+))?$", RegexOptions.IgnoreCase)]
            private static partial Regex _tagRegex { get; }

            /// <summary>
            /// リリースのタグ名から読み取る
            /// </summary>
            /// <returns>読み取れない形のタグのときは null</returns>
            public static ReleaseVersion? Parse(string tagName)
            {
                var match = _tagRegex.Match(tagName.Trim());
                if (!match.Success) return null;

                var major = int.Parse(match.Groups["major"].Value, CultureInfo.InvariantCulture);
                var minor = int.Parse(match.Groups["minor"].Value, CultureInfo.InvariantCulture);
                var hdr = match.Groups["hdr"].Success ? int.Parse(match.Groups["hdr"].Value, CultureInfo.InvariantCulture) : 0;
                return new ReleaseVersion(major, minor, hdr);
            }

            public int CompareTo(ReleaseVersion? other)
            {
                if (other is null) return 1;
                if (Major != other.Major) return Major.CompareTo(other.Major);
                if (Minor != other.Minor) return Minor.CompareTo(other.Minor);
                return HdrRevision.CompareTo(other.HdrRevision);
            }

            public override string ToString()
            {
                return HdrRevision > 0 ? $"{Major}.{Minor}-hdr.{HdrRevision}" : $"{Major}.{Minor}";
            }
        }
    }
}
