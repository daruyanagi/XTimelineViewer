using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.UI;

using XTimelineViewer.Models;
using XTimelineViewer.Services;

using XTimelineViewer.Views.Controls;

namespace XTimelineViewer.Views
{
    public sealed partial class MainWindow : Window
    {
        // ── WebView2 init ─────────────────────────────────────────────────────

        private static string BuildHideListHeaderJs(bool hide) => $$"""
            (function(hide){
                var id='xtv-hide-list-header';
                var s=document.getElementById(id);
                if(hide){
                    var path=window.location.pathname;
                    var css=[];
                    // 通知: 「通知」タイトル＋設定ギアを含むヘッダーブロックを非表示
                    // 直接子セレクタで深さを固定し、全祖先にマッチしないよう限定する
                    if(/^\/notifications/.test(path))
                        css.push('div:has(>div>div>div>div>div>a[data-testid="settingsAppBar"]){display:none!important}');
                    // 検索: 検索ボックス＋戻るボタンを含むヘッダーブロックを非表示
                    if(/^\/(search|explore)/.test(path))
                        css.push('div:has(>div>div>div>div>div>button[data-testid="app-bar-back"]){display:none!important}');
                    // リスト: 上部ナビバー＋リスト情報カード（バナー・作成者・メンバー数）を非表示
                    if(/^\/i\/lists\//.test(path)){
                        css.push('div:has(>div>div>div>div>div>button[data-testid="app-bar-back"]){display:none!important}');
                        css.push('[data-testid="cellInnerDiv"]:has(a[href*="/i/lists/"][href$="/members"]){display:none!important}');
                    }
                    // ブックマーク: 上部ナビバー＋空フォルダの説明文を非表示。
                    // X の再編で /i/bookmarks は /i/history にリダイレクトされ、ブックマークは
                    // 「履歴」ページ配下のタブ（ブックマーク/いいね）になった。パス判定に
                    // /i/history を追加する (#329)。旧パスもリダイレクト元として残しておく。
                    // 「履歴」見出しは app-bar-back を含むヘッダーブロック側に入るため、
                    // 従来の :has(h2) セレクタ（#115）は不要になった。タブ行は別ブロックなので
                    // 巻き込まれず、ブックマーク/いいねの切り替えは残る。
                    if(/^\/(i\/history|i\/bookmarks|bookmarks)/.test(path)){
                        css.push('div:has(>div>div>div>div>div>button[data-testid="app-bar-back"]){display:none!important}');
                        css.push('[data-testid="emptyState"]{display:none!important}');
                    }
                    // プロフィール: ナビバー＋プロフィール情報カード（バナー・アバター・自己紹介・フォロー数）を非表示
                    if(/^\/[A-Za-z0-9_]+$/.test(path) &&
                       !/^\/(home|notifications|search|explore|bookmarks|messages|i)/.test(path)){
                        css.push('div:has(>div>div>div>div>div>button[data-testid="app-bar-back"]){display:none!important}');
                        css.push('div:has(>a[href$="/header_photo"]){display:none!important}');
                    }
                    if(css.length){
                        if(!s){s=document.createElement('style');s.id=id;document.head.appendChild(s);}
                        s.textContent=css.join('');
                    }else{
                        if(s)s.remove();
                    }
                }else{
                    if(s)s.remove();
                }
            })({{(hide ? "true" : "false")}});
            """;

        private static async Task ApplyHideListHeaderAsync(
            Microsoft.UI.Xaml.Controls.WebView2 webView, bool hide)
        {
            await webView.CoreWebView2.ExecuteScriptAsync(BuildHideListHeaderJs(hide));
        }

        private static string BuildHideSidebarJs(bool hide) => $$"""
            (function(hide){
                var id='xtv-hide-sidebar';
                var s=document.getElementById(id);
                if(hide){
                    if(!s){s=document.createElement('style');s.id=id;
                           s.textContent='header[role="banner"]{display:none!important}';
                           document.head.appendChild(s);}
                }else{
                    if(s)s.remove();
                }
            })({{(hide ? "true" : "false")}});
            """;

        private static async Task ApplyHideSidebarAsync(
            Microsoft.UI.Xaml.Controls.WebView2 webView, bool hide)
        {
            await webView.CoreWebView2.ExecuteScriptAsync(BuildHideSidebarJs(hide));
        }

        // 編集状態レポーター（#258）。全ペインに注入し、編集中（モーダル表示／編集要素フォーカス）に
        // なったら postMessage('editing:true'/'editing:false') で C# に通知する。C# 側は「いずれかの
        // ペインが編集中」を集約してホーム自動更新を一時停止する（別ペインの下書き消失を防ぐ）。
        private static readonly string EditStateReporterScript = ScriptLoader.Get("EditStateReporter");

        // メディア拡大ボタンのオーバーレイ（試験機能 #293）。全ペインに注入し、タイムライン上の
        // 画像・動画コンテナに「⛶」ボタンを重ねる。押すとメディアを全画面表示し（＝メディアだけに
        // フォーカス）、WebView2 の ContainsFullScreenElement が立って既存の全画面フック（#291）で
        // ペインが画面いっぱいに拡大される。全画面中は「✕」ボタンを重ね、Esc とあわせて戻れる。
        // window._xtvMediaOverlayEnabled で ON/OFF を制御する。
        //   ・画像（#295）: 内部 <img> を専用ビューア div に入れて全画面化する。div は背景黒・
        //     object-fit:contain なので、コンテナごと全画面にしていた頃の上下見切れが起きない。
        //     さらに src の name=... を orig へ差し替えて拡大時だけ高解像度版を読み込む。
        //   ・動画: 従来どおりコンテナを全画面化してカスタムコントロールを保つ。
        private static readonly string MediaOverlayButtonScript = ScriptLoader.Get("MediaOverlayButton");

        /// <summary>現在の設定を、メディア拡大ボタンの JS 制御変数へ反映するスニペット（#293）。
        /// フレーム保存（#299）のローカライズ文言もここで JS へ渡す。</summary>
        private string BuildMediaOverlayButtonConfigJs()
        {
            var labels = System.Text.Json.JsonSerializer.Serialize(new
            {
                tip              = R.Get("MediaFrameSave_Tooltip"),
                saved            = R.Get("MediaFrameSave_Saved"),
                failed           = R.Get("MediaFrameSave_Failed"),
                gifTip           = R.Get("MediaFrameSave_GifTooltip"),
                gifSaved         = R.Get("MediaFrameSave_GifSaved"),
                dlTip            = R.Get("MediaFrameSave_DownloadTooltip"),
                imgSaved         = R.Get("MediaFrameSave_ImgSaved"),
                videoSaved       = R.Get("MediaFrameSave_VideoSaved"),
                videoUnavailable = R.Get("MediaFrameSave_VideoUnavailable"),
                openFolder       = R.Get("MediaFrameSave_OpenFolder"),
                downloading      = R.Get("MediaFrameSave_Downloading"),
                help             = R.Get("MediaFrameSave_HelpLink"),
            });
            return $"window._xtvMediaOverlayEnabled = {(_appSettings.MediaOverlayButtonEnabled ? "true" : "false")};"
                 + $"window._xtvFrameSaveEnabled = {(_appSettings.VideoFrameSaveEnabled ? "true" : "false")};"
                 + $"window._xtvFrameSaveL = {labels};";
        }

        /// <summary>メディア拡大ボタンの ON/OFF を各ペインへ即時反映する（#293）。</summary>
        private async Task ApplyMediaOverlayButtonAsync(WebView2 webView)
        {
            try
            {
                await webView.CoreWebView2.ExecuteScriptAsync(BuildMediaOverlayButtonConfigJs());
                await webView.CoreWebView2.ExecuteScriptAsync("window._xtvMediaBtnRescan && window._xtvMediaBtnRescan();");
            }
            catch { /* ページ遷移中や破棄済みだと落ちる。常態なので記録するとノイズになる */ }
        }

        // ポストのタイムスタンプ隣に「直前のポスト・リポストを検索」ボタン（🔎）を添える（試験機能 #315/#319）。
        // ［…］メニューへの注入はフォロー解除/ブロック等と隣接して誤爆しやすく、メニュー DOM 依存で
        // 壊れやすいので、タイムスタンプの直後に自前ボタンを置く方式にした。ホバーで薄く現れる。
        // クリックで C# へ searchPriorRepost:<handle>|<T(unix秒)> を送る。
        private static readonly string PriorRepostSearchScript = ScriptLoader.Get("PriorRepostSearch");

        /// <summary>「直前のリポストを検索」の ON/OFF とボタン文言を JS へ渡す（#315）。</summary>
        private string BuildPriorRepostConfigJs()
            => $"window._xtvPriorRepostEnabled = {(_appSettings.PriorRepostSearchEnabled ? "true" : "false")};"
             + $"window._xtvPriorRepostLabel = {System.Text.Json.JsonSerializer.Serialize(R.Get("PriorRepostSearch_ButtonLabel"))};";

        /// <summary>「直前のリポストを検索」の設定を各ペインへ即時反映する（#315）。</summary>
        private async Task ApplyPriorRepostSearchAsync(WebView2 webView)
        {
            try
            {
                await webView.CoreWebView2.ExecuteScriptAsync(BuildPriorRepostConfigJs());
                await webView.CoreWebView2.ExecuteScriptAsync("window._xtvPriorScan && window._xtvPriorScan();");
            }
            catch { /* ページ遷移中や破棄済みだと落ちる。常態なので記録するとノイズになる */ }
        }

        /// <summary>cfg がホームタイムラインかどうか。</summary>
        private static bool IsHomeConfig(TimelineConfig cfg) => UrlHelper.IsHomeUrl(cfg.Url);

        // ホームタイムライン自動更新（#207）。同梱拡張 TwitterTimelineLoader（TLLoader_main.js）の
        // ロジックをできるだけ忠実に移植。/home でページ先頭にいるとき一定間隔で
        // ホームタブ（a[data-testid="AppTabBar_Home_Link"]）を click して新着を取り込む。
        // 変更点: chrome.storage 依存を撤去し、window._xtvHomeAutoLoadEnabled / _xtvHomeAutoLoadIntervalMs で制御。
        //         状態（稼働中/一時停止/オフ）を postMessage('homeAutoLoad:...') でアプリに通知し、
        //         ヘッダーのインジケーターへ反映する。参考: https://qiita.com/ryounagaoka/items/a48d3a4c4faf78a99ae5
        private static readonly string HomeAutoLoadScript = ScriptLoader.Get("HomeAutoLoad");

        /// <summary>現在の設定（ON/OFF・間隔）を JS の制御変数へ反映するスニペット。</summary>
        private string BuildHomeAutoLoadConfigJs()
        {
            var enabled = _appSettings.HomeAutoLoadEnabled ? "true" : "false";
            var ms = Math.Max(5, _appSettings.HomeAutoLoadIntervalSeconds) * 1000;
            return $"window._xtvHomeAutoLoadEnabled = {enabled}; window._xtvHomeAutoLoadIntervalMs = {ms};";
        }

        /// <summary>注入済みのホーム自動更新スクリプトへ現在の設定を即時反映する。</summary>
        private async Task ApplyHomeAutoLoadAsync(WebView2 webView)
        {
            try { await webView.CoreWebView2.ExecuteScriptAsync(BuildHomeAutoLoadConfigJs()); }
            catch { /* ページ遷移中や破棄済みだと落ちる。常態なので記録するとノイズになる */ }
        }

        /// <summary>いずれかのペインが編集中かを全ペインの JS（window._xtvAnyComposing）へ反映する（#258）。</summary>
        private void UpdateAnyComposing()
        {
            var any = _composingWebViews.Count > 0 ? "true" : "false";
            foreach (var pane in Panes)
                if (pane.WebView.CoreWebView2 is not null)
                    pane.WebView.CoreWebView2.ExecuteScriptAsync($"window._xtvAnyComposing = {any};").AsTask().FireAndForget("ExecuteScript");
        }

        private static bool EffectiveHideCompose(TimelineConfig cfg, string currentUrl) =>
            cfg.HideCompose && !currentUrl.Contains("compose/post", StringComparison.OrdinalIgnoreCase);

        private static string BuildHideComposeJs(bool hide) => $$"""
            (function(hide){
                var id='xtv-hide-compose';
                var s=document.getElementById(id);
                if(hide){
                    if(!s){s=document.createElement('style');s.id=id;
                           s.textContent='.r-1h8ys4a{display:none!important}';
                           document.head.appendChild(s);}
                }else{
                    if(s)s.remove();
                }
            })({{(hide ? "true" : "false")}});
            """;

        private static async Task ApplyHideComposeAsync(
            Microsoft.UI.Xaml.Controls.WebView2 webView, bool hide)
        {
            await webView.CoreWebView2.ExecuteScriptAsync(BuildHideComposeJs(hide));
        }

        /// <summary>
        /// 拡張機能をこの WebView2 のプロファイルへ読み込む（#397）。
        ///
        /// 拡張機能は <c>CoreWebView2Profile</c> 単位で登録される。以前は
        /// アプリ起動につき一度しか走らず、<b>最初に作られた WebView2 の
        /// プロファイルにしか入らなかった</b>。どのプロファイルになるかは
        /// ペインの並びと生成順まかせで、後から追加したプロファイルには入らない。
        ///
        /// ペインの WebView2 初期化から呼ばれるので、プロファイル単位にするだけで
        /// 後から追加したプロファイルも自然に拾える。
        /// </summary>
        private async Task LoadExtensionsAsync(WebView2 webView, string profileId)
        {
            if (!_extensionsLoadedProfiles.Add(profileId)) return;

            var extensionsDir = GetExtensionsDir();
            if (!Directory.Exists(extensionsDir)) return;

            var errors = new System.Text.StringBuilder();

            // manifest.json を持たないフォルダーは WebView2 が受け付けない。
            // 展開しそこなった残骸などを拾って、毎回エラーを出さないようにする。
            foreach (var extDir in ExtensionStore.EnumerateExtensionDirs(extensionsDir))
            {
                try
                {
                    // 登録は永続化されるが、同じものを足し直しても問題ない
                    // （従来から起動のたびに呼んでおり、エラーになっていない）。
                    var ext = await webView.CoreWebView2.Profile.AddBrowserExtensionAsync(extDir);

                    // 有効・無効を復元する（#398）。登録しただけでは常に有効なので、
                    // ここで落とさないと「設定では OFF なのに効いている」になる。
                    var key     = ExtensionStateStore.KeyOf(extDir);
                    var enabled = ExtensionStateStore.IsEnabled(_appSettings.ExtensionStates, key, profileId);
                    if (!enabled) await ext.EnableAsync(false);

                    _liveExtensions[(profileId, key)] = ext;

                    // 一覧とツールバーへ出すのは拡張機能ごとに 1 回だけ。読み込みは
                    // プロファイルごとに走るので、素直に呼ぶと同じボタンが並ぶ。
                    if (_surfacedExtensionIds.Add(ext.Id)) AddExtensionButton(ext, extDir);
                }
                catch (Exception ex)
                {
                    AppLog.Error($"LoadExtensions({Path.GetFileName(extDir)}, {profileId})", ex);

                    // 同じ失敗をプロファイルの数だけ知らせない。
                    if (!_reportedExtensionErrors.Add(extDir)) continue;

                    errors.AppendLine($"・{Path.GetFileName(extDir)}");
                    errors.AppendLine($"  {ex}");
                }
            }

            if (errors.Length > 0)
            {
                var dlg = new ContentDialog
                {
                    Title           = R.Get("ExtLoadError_Title"),
                    Content         = new ScrollViewer
                    {
                        MaxHeight = 300,
                        Content   = new TextBlock
                        {
                            Text       = errors.ToString().TrimEnd()
                            + "\n\n" + webView.CoreWebView2.Environment.BrowserVersionString,
                            FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                            FontSize   = 12,
                            IsTextSelectionEnabled = true,
                            TextWrapping = TextWrapping.Wrap
                        }
                    },
                    CloseButtonText = R.Get("Button_Close"),
                    XamlRoot        = Content.XamlRoot
                };
                await ShowDialogAsync(dlg);
            }
        }

        internal static ExtensionInfo ReadExtensionManifest(string extDir, string? extensionId = null, string? nameOverride = null)
        {
            string name     = nameOverride ?? Path.GetFileName(extDir);
            string? optPage     = null;
            string? iconPath    = null;
            string? homepageUrl = null;
            var manifestPath = Path.Combine(extDir, "manifest.json");
            if (File.Exists(manifestPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("name", out var nameProp) && nameOverride is null)
                    name = nameProp.GetString() ?? name;
                if (root.TryGetProperty("options_ui", out var optUi) &&
                    optUi.TryGetProperty("page", out var page))
                    optPage = page.GetString();
                if (root.TryGetProperty("icons", out var icons))
                {
                    foreach (var size in new[] { "48", "32", "128", "16" })
                    {
                        if (icons.TryGetProperty(size, out var iconProp))
                        {
                            var iconFile = iconProp.GetString();
                            if (iconFile is not null)
                            {
                                var full = Path.Combine(extDir, iconFile);
                                if (File.Exists(full)) { iconPath = full; break; }
                            }
                        }
                    }
                }
                if (root.TryGetProperty("homepage_url", out var hp))
                    homepageUrl = hp.GetString();
                if (homepageUrl is null &&
                    root.TryGetProperty("update_url", out var updateUrl) &&
                    updateUrl.GetString()?.Contains("clients2.google.com") == true)
                {
                    homepageUrl = $"https://chromewebstore.google.com/detail/{Path.GetFileName(extDir)}";
                }
            }
            return new ExtensionInfo(name, extDir, iconPath, optPage, homepageUrl, extensionId);
        }

        /// <summary>
        /// 拡張機能をこのプロファイルで有効・無効にする（#398）。
        ///
        /// まだ読み込まれていないプロファイル（ペインが無い等）については、
        /// 記録だけ残す。次にそのプロファイルのペインが作られたときに反映される。
        /// </summary>
        internal async Task SetExtensionEnabledAsync(string key, string profileId, bool enabled)
        {
            ExtensionStateStore.SetEnabled(_appSettings.ExtensionStates, key, profileId, enabled);
            SaveSettings();

            if (!_liveExtensions.TryGetValue((profileId, key), out var ext)) return;

            try
            {
                await ext.EnableAsync(enabled);
                AppLog.Debug($"Extension: {key} を {profileId} で {(enabled ? "有効" : "無効")} にした");
            }
            catch (Exception ex)
            {
                // 記録は残っているので、次の起動では反映される。
                AppLog.Error($"SetExtensionEnabled({key}, {profileId})", ex);
            }
        }

        /// <summary>
        /// 拡張機能をアンインストールする（#398）。成功したら true。
        ///
        /// 登録はプロファイルごとに永続化されるので、<b>フォルダーを消すだけでは
        /// 各プロファイルに登録が残る</b>。先に全プロファイルから登録を外し、
        /// それからフォルダーを消す。順序を逆にすると、登録だけ残って壊れた状態になる。
        ///
        /// <b>拡張機能単位の状態を持つ入れ物は、ここで全部片付ける。</b>
        /// 一つでも取りこぼすと、入れ直したときに壊れた形で残る（#419）。
        /// 取りこぼしは <c>ExtensionStructureTests</c> が見張っている。
        /// </summary>
        internal async Task<bool> UninstallExtensionAsync(string key)
        {
            var targets = _liveExtensions.Where(kv => string.Equals(kv.Key.Key, key, StringComparison.OrdinalIgnoreCase))
                                         .ToList();

            // 登録を外す前に控える。外した後では ext.Id を引けない。
            var surfacedIds = targets.Select(kv => kv.Value.Id).ToList();

            foreach (var (id, ext) in targets)
            {
                try
                {
                    await ext.RemoveAsync();
                    _liveExtensions.Remove(id);
                }
                catch (Exception ex)
                {
                    // 1 つでも外れないならフォルダーは消さない。消してしまうと
                    // 登録だけ残って壊れた状態になる。
                    AppLog.Error($"UninstallExtension({key}, {id.ProfileId})", ex);
                    return false;
                }
            }

            var dir = Path.Combine(GetExtensionsDir(), key);
            if (!ExtensionStateStore.DeleteFolder(dir)) return false;

            ExtensionStateStore.Forget(_appSettings.ExtensionStates, key);
            SaveSettings();

            // ツールバーのボタンと一覧から取り除く
            if (_extensionButtons.Remove(key, out var btn))
                (btn.Parent as Panel)?.Children.Remove(btn);
            _loadedExtensions.RemoveAll(e =>
                string.Equals(Path.GetFileName(e.DirectoryPath), key, StringComparison.OrdinalIgnoreCase));

            // 「もう一覧へ出した」印も落とす（#419）。
            // 展開済み拡張機能の ID は Chromium がフォルダーの絶対パスから決めるので、
            // 同じものを入れ直すと ID も同じになる。残したままだと
            // AddExtensionButton が二度と呼ばれず、再インストールしても一覧に出ない。
            foreach (var id in surfacedIds) _surfacedExtensionIds.Remove(id);

            // 読み込みに失敗して知らせた記録も落とす。残すと、入れ直して
            // また失敗したときに黙って読み込まれないだけになる。
            _reportedExtensionErrors.Remove(dir);

            AppLog.Debug($"Extension: {key} をアンインストールした");
            return true;
        }

        /// <summary>
        /// GitHub のリリースから拡張機能を入れる（#399）。
        ///
        /// 取ってきて中身を確かめるところまでを行い、<b>置くかどうかは呼び出し側</b>に委ねる。
        /// 拡張機能は X のページ上で任意のコードを実行できるので、
        /// 何を許すことになるのかを見せてから確定させる。
        /// </summary>
        internal Task<(ExtensionInstallRunner.Status Status, IReadOnlyList<ExtensionInstaller.Candidate> Candidates)>
            FindExtensionCandidatesAsync(string repoUrl, CancellationToken ct)
            => new ExtensionInstallRunner(_downloadHttp).FindCandidatesAsync(repoUrl, ct);

        internal Task<ExtensionInstallRunner.Prepared> PrepareExtensionAsync(
            ExtensionInstaller.Candidate candidate, IProgress<double>? progress, CancellationToken ct,
            string? repoUrl = null)
            => new ExtensionInstallRunner(_downloadHttp)
                   .PrepareAsync(candidate, GetExtensionsDir(), progress, ct, repoUrl: repoUrl);

        /// <summary>
        /// 確認が取れた拡張機能を置き、いま開いているプロファイルへ読み込む（#399）。
        /// </summary>
        internal async Task<bool> CommitExtensionAsync(ExtensionInstallRunner.Prepared prepared)
        {
            var dir = GetExtensionsDir();
            if (!ExtensionInstallRunner.Commit(prepared, dir)) return false;

            // 置いただけでは効かない。読み込み済みのプロファイルへ入れて回る。
            var extDir = Path.Combine(dir, prepared.FolderName!);
            var key    = ExtensionStateStore.KeyOf(extDir);

            // どこから入れたかを残す（#404）。後から一覧に出すためと、
            // 更新があるかを調べるため。ここでしか分からない情報。
            ExtensionStateStore.SetSource(_appSettings.ExtensionStates, key,
                                          prepared.RepoUrl, prepared.SourceUrl);
            SaveSettings();

            foreach (var profileId in _extensionsLoadedProfiles.ToList())
            {
                var webView = Panes.FirstOrDefault(pane => pane.Config.ProfileId == profileId)?.WebView;
                if (webView?.CoreWebView2 is null) continue;

                try
                {
                    var ext = await webView.CoreWebView2.Profile.AddBrowserExtensionAsync(extDir);
                    _liveExtensions[(profileId, key)] = ext;
                    if (_surfacedExtensionIds.Add(ext.Id)) AddExtensionButton(ext, extDir);
                }
                catch (Exception ex)
                {
                    // 入れたものが今すぐ効かないだけ。次の起動では読み込まれる。
                    AppLog.Error($"CommitExtension({key}, {profileId})", ex);
                }
            }

            return true;
        }

        /// <summary>
        /// 拡張機能に新しい版があるかを調べる（#406）。
        /// 入手先（#404）を記録していないもの（手で直置きしたもの）は対象外。
        /// </summary>
        /// <summary>
        /// 今この拡張機能を調べるべきか（#432）。
        /// 拡張機能ページを開いたときの自動チェックの可否。
        /// </summary>
        internal bool IsExtensionUpdateCheckDue(string key)
            => ExtensionUpdateCheck.IsDue(
                   _appSettings.ExtensionStates.TryGetValue(key, out var st) ? st : null,
                   DateTimeOffset.Now);

        /// <summary>前回調べた結果（#432）。叩き直さずに出すためのもの。</summary>
        internal (ExtensionUpdateCheck.Cached State, string? Tag) CachedExtensionUpdate(string key)
            => ExtensionUpdateCheck.CachedResult(
                   _appSettings.ExtensionStates.TryGetValue(key, out var st) ? st : null,
                   ExtensionUpdater.InstalledVersion(Path.Combine(GetExtensionsDir(), key)));

        /// <summary>調べた結果を残す（#432）。tag が null なら「最新だった」。</summary>
        internal void RecordExtensionUpdateCheck(string key, string? tag)
        {
            ExtensionUpdateCheck.Record(_appSettings.ExtensionStates, key, tag, DateTimeOffset.Now);
            SaveSettings();
        }

        internal async Task<(bool HasUpdate, string? Tag)> CheckExtensionUpdateAsync(
            string key, CancellationToken ct)
        {
            if (!_appSettings.ExtensionStates.TryGetValue(key, out var st) ||
                string.IsNullOrWhiteSpace(st.SourceRepoUrl))
                return (false, null);

            var parsed = ExtensionInstaller.ParseRepoUrl(st.SourceRepoUrl);
            if (parsed is null) return (false, null);

            try
            {
                using var req = new System.Net.Http.HttpRequestMessage(
                    System.Net.Http.HttpMethod.Get,
                    ExtensionInstaller.LatestReleaseApiFor(parsed.Value.Owner, parsed.Value.Repo));
                req.Headers.TryAddWithoutValidation("User-Agent", "XTimelineViewer");
                req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

                using var resp = await _downloadHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return (false, null);

                var json = await resp.Content.ReadAsStringAsync(ct);
                var tag  = ExtensionUpdater.TagOf(json);
                var installed = ExtensionUpdater.InstalledVersion(Path.Combine(GetExtensionsDir(), key));

                return (ExtensionUpdater.IsNewer(installed, tag), tag);
            }
            catch (Exception ex)
            {
                AppLog.Debug($"CheckExtensionUpdate({key}): {ex.Message}");
                return (false, null);
            }
        }

        /// <summary>
        /// 拡張機能を更新する（#406）。
        ///
        /// フォルダー名はリポジトリ名から作るので<b>更新しても変わらない</b>。
        /// 拡張機能 ID もパスから導出されるため変わらず、有効・無効の記録も引き継がれる。
        ///
        /// 「更新できなかった」はやり直せるが「更新に失敗して壊れた」は戻せないので、
        /// <b>新しいものを取り切ってから</b>既存を置き換える。
        /// </summary>
        internal async Task<bool> UpdateExtensionAsync(string key, CancellationToken ct)
        {
            if (!_appSettings.ExtensionStates.TryGetValue(key, out var st) ||
                string.IsNullOrWhiteSpace(st.SourceRepoUrl))
                return false;

            var runner = new ExtensionInstallRunner(_downloadHttp);

            var (status, candidates) = await runner.FindCandidatesAsync(st.SourceRepoUrl, ct);
            if (status != ExtensionInstallRunner.Status.Ok || candidates.Count == 0) return false;

            // 前回入れたものと同じ資産を選ぶ。名前が変わっていたら先頭に落とす。
            var candidate = candidates.FirstOrDefault(
                                c => string.Equals(c.DownloadUrl, st.SourceAssetUrl, StringComparison.Ordinal))
                            ?? candidates[0];

            var dir = GetExtensionsDir();
            var extDir = Path.Combine(dir, key);

            // 既に入っている＝Prepare は AlreadyInstalled で止まるので、
            // 一時の場所へ展開させてから自分で入れ替える。
            var staging = Path.Combine(dir, key + ".new");
            ExtensionStateStore.DeleteFolder(staging);

            var prepared = await runner.PrepareAsync(candidate, dir, null, ct, repoUrl: st.SourceRepoUrl,
                                                     folderNameOverride: key + ".new");
            if (prepared.Status != ExtensionInstallRunner.Status.Ok)
            {
                AppLog.Debug($"UpdateExtension({key}): 取得に失敗 {prepared.Status}");
                return false;
            }

            // ここまでで既存には触れていない。取り切れたので入れ替える。
            try
            {
                foreach (var (id, ext) in _liveExtensions
                                          .Where(kv => string.Equals(kv.Key.Key, key, StringComparison.OrdinalIgnoreCase))
                                          .ToList())
                {
                    try { await ext.RemoveAsync(); } catch (Exception ex) { AppLog.Debug($"UpdateExtension: 登録解除に失敗 {ex.Message}"); }
                    _liveExtensions.Remove(id);
                }

                var backup = extDir + ".old";
                ExtensionStateStore.DeleteFolder(backup);
                if (Directory.Exists(extDir)) Directory.Move(extDir, backup);

                try
                {
                    ExtensionStore.CopyDirectory(prepared.StagedRoot!, extDir);
                }
                catch
                {
                    // 置き換えに失敗したら旧版へ戻す。動いていたものを壊さない。
                    if (Directory.Exists(extDir)) ExtensionStateStore.DeleteFolder(extDir);
                    if (Directory.Exists(backup)) Directory.Move(backup, extDir);
                    throw;
                }

                ExtensionStateStore.DeleteFolder(backup);
                ExtensionStateStore.SetSource(_appSettings.ExtensionStates, key,
                                              st.SourceRepoUrl, candidate.DownloadUrl);
                SaveSettings();

                // 読み込み済みのプロファイルへ入れ直す
                foreach (var profileId in _extensionsLoadedProfiles.ToList())
                {
                    var webView = Panes.FirstOrDefault(pane => pane.Config.ProfileId == profileId)?.WebView;
                    if (webView?.CoreWebView2 is null) continue;

                    try
                    {
                        var added = await webView.CoreWebView2.Profile.AddBrowserExtensionAsync(extDir);
                        _liveExtensions[(profileId, key)] = added;

                        var enabled = ExtensionStateStore.IsEnabled(_appSettings.ExtensionStates, key, profileId);
                        if (!enabled) await added.EnableAsync(false);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error($"UpdateExtension(reload {key}, {profileId})", ex);
                    }
                }

                AppLog.Debug($"ExtensionUpdate: {key} を更新した（{candidate.DownloadUrl}）");
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error($"UpdateExtension({key})", ex);
                return false;
            }
            finally
            {
                ExtensionInstallRunner.Discard(prepared);
                ExtensionStateStore.DeleteFolder(staging);
            }
        }

        /// <summary>新しく追加されたプロファイルでの既定を変える（#398）。</summary>
        internal void SetExtensionDefault(string key, bool enabled)
        {
            ExtensionStateStore.SetEnabledByDefault(_appSettings.ExtensionStates, key, enabled);
            SaveSettings();
        }

        private void AddExtensionButton(CoreWebView2BrowserExtension ext, string extDir)
        {
            var info = ReadExtensionManifest(extDir, ext.Id, ext.Name);
            _loadedExtensions.Add(info);

            if (info.OptionsPage is null) return;

            object btnContent = info.IconPath is not null
                ? new Image
                {
                    Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(info.IconPath)),
                    Width = 20, Height = 20
                }
                : (object)"🧩";

            var btn = new Button
            {
                Content = btnContent,
                Width   = 32,
                Height  = 32,
                Padding = new Thickness(0),
            };
            ToolTipService.SetToolTip(btn, string.Format(R.Get("ExtSettings_Format"), info.Name));
            _extensionButtons[Path.GetFileName(extDir)] = btn;

            btn.Click += async (_, _) =>
            {
                await ShowExtensionSettingsDialogAsync(
                    info, ActiveExtensionProfileId(), Content.XamlRoot, LaunchUriByEdgeProfileAsync);
            };

            // 設定ボタン（末尾）の左隣に挿入
            int insertIdx = Math.Max(0, RightToolbar.Children.Count - 1);
            RightToolbar.Children.Insert(insertIdx, btn);
        }

        /// <summary>
        /// 拡張機能の設定ページを開く（#420）。
        ///
        /// <b>拡張機能の設定はプロファイルごとに別物。</b> WebView2 は拡張機能の
        /// ストレージをプロファイル単位で持つので、まとめて 1 つにはできない。
        /// どのプロファイルの設定を触っているのかをタイトルに出す。
        ///
        /// 以前は <c>"default"</c> 決め打ちだった（#136 の当時はプロファイルが
        /// 1 つしか無く、それで正しかった）。#157 でマルチプロファイルが入った
        /// あとは、どのペインも使っていないプロファイルを開きにいくことになり、
        /// 拡張機能が登録されていないので <c>chrome-extension://…</c> が
        /// ブロックされていた。
        /// </summary>
        /// <summary>
        /// 拡張機能の設定を開く相手のプロファイル（#420）。
        ///
        /// <b>起動直後は <c>_focusedPane</c> が null。</b> ペインを一度も
        /// クリックしていない状態で拡張機能ボタンを押されても、
        /// 使われていないプロファイルを開かないようにする。
        /// </summary>
        private string ActiveExtensionProfileId()
        {
            if (_focusedPane?.Config.ProfileId is { Length: > 0 } focused) return focused;
            if (_configs.FirstOrDefault()?.ProfileId is { Length: > 0 } first) return first;
            if (_appSettings.LastUsedProfileId is { Length: > 0 } last) return last;
            return "default";
        }

        /// <summary>画面に出す用のプロファイル名。見つからなければ ID をそのまま。</summary>
        private string ProfileNameOf(string profileId)
        {
            var name = _profiles.FirstOrDefault(p => p.Id == profileId)?.Name;
            return string.IsNullOrWhiteSpace(name) ? profileId : name;
        }

        internal async Task ShowExtensionSettingsDialogAsync(
            ExtensionInfo info, string profileId,
            Microsoft.UI.Xaml.XamlRoot xamlRoot, Func<Uri, Task> launchUri)
        {
            if (info.OptionsPage is null || info.ExtensionId is null) return;

            // 大きさは親ウィンドウに合わせる（#420）。480x200 の決め打ちでは
            // 設定ページが窮屈で、少し項目があるだけで縦にスクロールさせていた。
            // かといって大きく決め打ちすると、小さいウィンドウではみ出す。
            var rootSize   = xamlRoot.Size;
            var optWebView = new WebView2
            {
                Width  = Math.Clamp(rootSize.Width  * 0.75, 560, 960),
                Height = Math.Clamp(rootSize.Height * 0.70, 360, 720),
            };

            Uri.TryCreate(info.HomepageUrl, UriKind.Absolute, out var homepageUri);
            var linkText = homepageUri?.Host.Contains("chromewebstore.google.com") == true
                ? R.Get("ExtSettings_StoreLink")
                : R.Get("ExtSettings_Homepage");

            var dlg = new ContentDialog
            {
                Title                = string.Format(R.Get("ExtSettings_Format_Profile"),
                                                     info.Name, ProfileNameOf(profileId)),
                Content              = optWebView,
                SecondaryButtonText  = homepageUri is not null ? linkText : null,
                CloseButtonText      = R.Get("Button_Close"),
                XamlRoot             = xamlRoot
            };

            // ContentDialog の既定の最大幅・最大高さ（548 / 約 756）を上げる。
            // 上げないと、計算した WebView のサイズがそこで頭打ちになり、
            // はみ出した下端がダイアログに切り取られてスクロールもできない（#444）。
            // 画面からはみ出さないよう、上限はウィンドウのサイズにする。
            dlg.Resources["ContentDialogMaxWidth"]  = (double)rootSize.Width;
            dlg.Resources["ContentDialogMaxHeight"] = (double)rootSize.Height;

            if (homepageUri is not null)
                dlg.SecondaryButtonClick += (s, e) =>
                {
                    e.Cancel = true;
                    _ = launchUri(homepageUri);
                };

            var env = await GetOrCreateProfileEnvAsync(profileId);
            await optWebView.EnsureCoreWebView2Async(env);

            // ペインを 1 つも持たないプロファイルには、拡張機能がまだ登録されていない。
            // 登録されていないプロファイルで chrome-extension:// を開くとブロックされる。
            // 既に読み込み済みなら中で弾かれるので、素直に呼んでよい。
            await LoadExtensionsAsync(optWebView, profileId);
            var isDark = xamlRoot.Content is FrameworkElement fe
                && fe.ActualTheme == ElementTheme.Dark;
            optWebView.CoreWebView2.Profile.PreferredColorScheme = isDark
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;
            if (isDark)
            {
                optWebView.DefaultBackgroundColor = Windows.UI.Color.FromArgb(255, 32, 32, 32);
                optWebView.CoreWebView2.NavigationCompleted += async (s, e) =>
                {
                    await optWebView.CoreWebView2.ExecuteScriptAsync("""
                        if (!window.matchMedia('(prefers-color-scheme: dark)').matches ||
                            getComputedStyle(document.body).backgroundColor === 'rgb(255, 255, 255)') {
                            document.documentElement.style.cssText += 'background:#202020!important;color:#e0e0e0!important';
                            document.body.style.cssText += 'background:#202020!important;color:#e0e0e0!important';
                            document.querySelectorAll('input,select,textarea,button').forEach(el => {
                                el.style.cssText += 'background:#333!important;color:#e0e0e0!important;border-color:#555!important';
                            });
                        }
                    """);
                };
            }
            optWebView.Source = new Uri($"chrome-extension://{info.ExtensionId}/{info.OptionsPage}");
            await ShowDialogAsync(dlg);
        }

        // 実体は Services/AppLog.cs（#374）。以前はここと App.xaml.cs に
        // 同じ error.log へ書く実装が別々にあり、パスも書式も揃っていなかった。
        private static string LogFilePath => AppLog.FilePath;

        private static void LogError(string context, Exception ex) => AppLog.Error(context, ex);

        // 一時診断用（動画DL の GraphQL 働受調査、#310）。
        private static void LogDebug(string msg) => AppLog.Debug(msg);

        /// <summary>量の出る調査用の 1 行（#414）。diag.log へ流す。</summary>
        private static void LogDiag(string msg) => AppLog.Diag(msg);

        /// <summary>
        /// 現在アクティブなアカウントの X スクリーンネームをセッションからライブ取得する。
        /// 左ナビの「プロフィール」リンク（AppTabBar_Profile_Link）は委任アカウント切り替え後も
        /// アクティブなアカウントを指す。SPA のため NavigationCompleted 後に遅延描画されるので、
        /// 要素が現れるまで数回リトライする。取得できなければ（ログアウト等）null。
        /// </summary>
        private static async Task<string?> TryReadActiveScreenNameAsync(WebView2 webView, int attempts = 6)
        {
            for (int i = 0; i < attempts; i++)
            {
                try
                {
                    var result = await webView.CoreWebView2.ExecuteScriptAsync(
                        "document.querySelector('[data-testid=\"AppTabBar_Profile_Link\"]')?.href?.split('/').pop() ?? null");
                    if (result?.Trim('"') is { Length: > 0 } name && name != "null")
                        return name;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Profile] TryReadActiveScreenNameAsync failed: {ex.Message}");
                    return null;
                }
                await Task.Delay(700);
            }
            return null;
        }

        /// <summary>
        /// プロファイルの ScreenName が未保存なら、現在のセッションから補完する。
        /// ハンドル URL 解決の正の情報源はライブ取得（<see cref="EnsureHandleUrlAsync"/>）だが、
        /// このキャッシュは初回ナビゲーションのちらつき低減用の初期推測として残している (#211)。
        /// </summary>
        private async Task BackfillScreenNameAsync(WebView2 webView, string profileId)
        {
            var profile = _profiles.FirstOrDefault(p => p.Id == profileId);
            if (profile is null || profile.ScreenName is { Length: > 0 }) return;

            var name = await TryReadActiveScreenNameAsync(webView);
            if (name is { Length: > 0 } && profile.ScreenName is not { Length: > 0 })
            {
                profile.ScreenName = name;
                SaveProfiles();
                Debug.WriteLine($"[Profile] ScreenName backfilled: {profile.Name} -> @{name}");
            }
        }

        /// <summary>
        /// ハンドル依存タイムライン（<see cref="TimelineConfig.HandlePath"/>）の URL を、
        /// 現在アクティブなアカウントのハンドルでライブ解決する（#441）。いいね・
        /// プロフィール・メディア・リスト共通。委任アカウント切り替えにも追従する。
        /// 既に正しい URL ならナビゲートしない。
        /// </summary>
        private async Task EnsureHandleUrlAsync(WebView2 webView, TimelineConfig cfg)
        {
            if (cfg.HandlePath is not { } path || !HandleTimeline.IsKnown(path)) return;

            var handle = await TryReadActiveScreenNameAsync(webView);
            if (handle is not { Length: > 0 }) return;  // ログアウト等は何もしない

            var target = HandleTimeline.BuildUrl(handle, path);
            if (UrlHelper.IsOnBaseUrl(webView.CoreWebView2.Source, target)) return;  // 既に正しい

            cfg.Url = target;
            PaneOf(webView)?.UpdateUrlHeader();
            await SaveTimelinesAsync();
            webView.Source = new Uri(target);
            Debug.WriteLine($"[Handle] Resolved active URL: {target}");
        }

        private async Task InitWebViewAsync(WebView2 webView, TimelineConfig cfg)
        {
            try
            {
                var env = await GetOrCreateProfileEnvAsync(cfg.ProfileId);
                await webView.EnsureCoreWebView2Async(env);
                // パスワードの保存を有効にする (#440)。セッション切れでペイン内から再ログインしたときも
                // 保存の確認を出す。プロファイル単位の設定で、同じプロファイルの WebView2 で共有される。
                webView.CoreWebView2.Profile.IsPasswordAutosaveEnabled = true;
                webView.CoreWebView2.SourceChanged += (s, e) =>
                {
                    bool diverged = !UrlHelper.IsOnBaseUrl(webView.CoreWebView2.Source, cfg.Url);
                    if (diverged)
                    {
                        _urlDivergedWebViews.Add(webView);
                    }
                    else
                    {
                        _urlDivergedWebViews.Remove(webView);
                    }
                    EvaluateHardReloadPause(webView);

                    // 画像表示中はペインを一時拡大する（試験機能 #287）
                    if (_appSettings.MediaEnlargeEnabled &&
                        PaneOf(webView) is { } pane)
                    {
                        if (UrlHelper.IsMediaPhotoUrl(webView.CoreWebView2.Source))
                            EnlargePane(pane);
                        else if (_enlargedPane == pane)
                            RestorePaneSize();
                    }
                };

                // 動画の全画面ボタン（試験機能 #289）。ページが HTML 全画面 API を要求すると発火する。
                // 既定では WebView2 は自コントロール内で全画面表示するため、細いペイン内に収まって
                // 戻る導線が失われる。要求を検知してペインごと拡大し、全画面解除で元に戻す。
                // ユーザーが全画面ボタンを押したときだけ発火するので、動画の自動再生を誤検知しない。
                // 動画の全画面ボタン（#289）に加え、メディア拡大ボタン（#293）から requestFullscreen した
                // ときもここに合流する。どちらのトグルも OFF なら何もしない。
                webView.CoreWebView2.ContainsFullScreenElementChanged += (s, e) =>
                {
                    if (!_appSettings.VideoEnlargeEnabled && !_appSettings.MediaOverlayButtonEnabled) return;
                    if (PaneOf(webView) is not { } pane) return;
                    if (webView.CoreWebView2.ContainsFullScreenElement)
                        EnlargePane(pane);
                    else if (_enlargedPane == pane)
                        RestorePaneSize();
                };

                // 動画DL 用（#304・試験機能）：GraphQL レスポンスを傍受し、progressive MP4 の直 URL を
                // statusId 毎に保持する。JS からの直 fetch は CORS 不可のため、ここで拾って DL 時に使う。
                webView.CoreWebView2.WebResourceResponseReceived += (s, args) =>
                {
                    if (!_appSettings.VideoFrameSaveEnabled) return;
                    if (args.Request.Uri.IndexOf("/graphql/", StringComparison.OrdinalIgnoreCase) < 0) return;
                    CaptureVideoVariantsAsync(args).FireAndForget(nameof(CaptureVideoVariantsAsync));
                };

                await LoadExtensionsAsync(webView, cfg.ProfileId);
                ApplyThemeToWebViews();
            }
            catch (Exception ex)
            {
                LogError($"InitWebViewAsync (url={cfg.Url})", ex);

                // XamlRoot が準備できていない場合があるので、ループで待機する
                for (int i = 0; i < 20 && Content.XamlRoot is null; i++)
                    await Task.Delay(100);

                if (Content.XamlRoot is not null)
                {
                    var dlg = new ContentDialog
                    {
                        Title           = R.Get("WebViewInitError_Title"),
                        Content         = new ScrollViewer
                        {
                            MaxHeight = 300,
                            Content   = new TextBlock
                            {
                                Text = $"ログ: {LogFilePath}\n\n{ex}",
                                FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                                FontSize   = 12,
                                IsTextSelectionEnabled = true,
                                TextWrapping = TextWrapping.Wrap
                            }
                        },
                        CloseButtonText = R.Get("Button_Close"),
                        XamlRoot        = Content.XamlRoot
                    };
                    await ShowDialogAsync(dlg);
                }
                return;
            }

            // ここから先も初期化の一部だが、従来は上の try/catch の範囲外だった。
            // fire-and-forget（_ = InitWebViewAsync(...)）で呼ばれるため、例外が発生しても
            // 誰も観測できず無言で失敗していた (#339)。メソッド全体を保護する。
            try
            {



                // キーボードショートカット：ブラウザ既定アクセラレータを無効化し JS で代替処理
                webView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
                await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(KeyboardShortcutScript);
                await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(TimestampInterceptScript);
                // 編集状態レポーター（#258）：全ペインに注入し、編集中（リプライ/引用）を C# へ通知する。
                await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(EditStateReporterScript);
                // メディア拡大ボタン（#293）：全ペインに注入。config を先に入れてから本体を注入する。
                await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(BuildMediaOverlayButtonConfigJs());
                await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(MediaOverlayButtonScript);
                // ［…］メニューに「直前のリポストを検索」（#315）：全ペインに注入。config を先に入れてから本体を注入する。
                await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(BuildPriorRepostConfigJs());
                await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(PriorRepostSearchScript);
                // ホーム自動更新（#207）。ホームペインにのみ注入し、設定で ON/OFF・間隔を制御する。
                if (IsHomeConfig(cfg))
                {
                    await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(BuildHomeAutoLoadConfigJs());
                    await webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(HomeAutoLoadScript);
                }
                webView.CoreWebView2.WebMessageReceived += (s, e) =>
                    OnWebViewMessageReceived(webView, e.TryGetWebMessageAsString());

                // 外部リンクをシステム既定ブラウザーまたは指定 Edge プロファイルで開く
                webView.CoreWebView2.NewWindowRequested += async (s, args) =>
                {
                    args.Handled = true;
                    await LaunchUriByEdgeProfileAsync(new Uri(args.Uri));
                };

                webView.CoreWebView2.NavigationStarting += async (s, args) =>
                {
                    if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var nav)) return;

                    if (Uri.TryCreate(cfg.Url, UriKind.Absolute, out var origin) &&
                        !nav.Host.Equals(origin.Host, StringComparison.OrdinalIgnoreCase))
                    {
                        args.Cancel = true;
                        await LaunchUriByEdgeProfileAsync(nav);
                        return;
                    }

                };

                webView.CoreWebView2.NavigationCompleted += async (s, args) =>
                {
                    if (args.IsSuccess)
                    {
                        await ApplyHideSidebarAsync(webView, cfg.HideSidebar);
                        await ApplyHideComposeAsync(webView, EffectiveHideCompose(cfg, webView.CoreWebView2.Source));
                        await ApplyHideListHeaderAsync(webView, cfg.HideListHeader);

                        var tsFlag = _appSettings.OpenTimestampInBrowser ? "true" : "false";
                        await webView.CoreWebView2.ExecuteScriptAsync(
                            $"window._xtvOpenTimestampInBrowser = {tsFlag};");

                        // プロファイルのスクリーンネームが未取得なら、ログイン中セッションから補完する
                        // （初期推測用のキャッシュ。ハンドル URL 解決の正は EnsureHandleUrlAsync）。
                        await BackfillScreenNameAsync(webView, cfg.ProfileId);

                        // リスト一覧はアクティブアカウントのハンドルでライブ解決する（委任アカウント対応 #211）
                        await EnsureHandleUrlAsync(webView, cfg);
                    }
                };

                webView.CoreWebView2.SourceChanged += async (s, args) =>
                {
                    if (cfg.HideCompose)
                        await ApplyHideComposeAsync(webView, EffectiveHideCompose(cfg, webView.CoreWebView2.Source));
                    if (cfg.HideListHeader)
                        await ApplyHideListHeaderAsync(webView, cfg.HideListHeader);
                };

                webView.Source = new Uri(cfg.Url);
                StartHardReloadTimer(webView, cfg);
            }
            catch (Exception ex)
            {
                LogError($"InitWebViewAsync/post-init (url={cfg.Url})", ex);
            }
        }
    }
}
