using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using MidiAutoPlayer.Services;

namespace MidiAutoPlayer.Dialogs;

public partial class OnlineAccountsWindow : Window
{
    private readonly AppConfig _config;
    private readonly OnlineLibraryService _onlineService;
    private bool _advancedExpanded;
    private int _activeTab;

    public bool Changed { get; private set; }

    public OnlineAccountsWindow(AppConfig config, OnlineLibraryService onlineService)
    {
        InitializeComponent();
        _config = config;
        _onlineService = onlineService;

        SourceInitialized += (_, _) =>
        {
            WindowBoundsHelper.SetImmersiveDarkTitleBar(new WindowInteropHelper(this).Handle, _config.IsDarkTheme);
        };

        RefreshGitHubUi();
        RefreshCustomSourcesUi();
        ApplyAdaptiveWindowSize();
    }

    private void ApplyAdaptiveWindowSize()
    {
        if (_activeTab == 1)
        {
            Width = Math.Max(Width, 580);
            Height = 460;
            return;
        }

        if (_advancedExpanded)
        {
            Width = Math.Max(Width, 620);
            Height = 490;
        }
        else
        {
            bool loggedIn = !string.IsNullOrWhiteSpace(_onlineService.GetGitHubToken());
            Width = 520;
            Height = loggedIn ? 225 : 295;
        }
    }

    private void RefreshGitHubUi()
    {
        bool loggedIn = !string.IsNullOrWhiteSpace(_onlineService.GetGitHubToken());
        PanelGhLoggedIn.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
        PanelGhLoggedOut.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
        TxtGhLoggedInUser.Text = $"@{(_config.Online.GitHubUsername is { Length: > 0 } u ? u : "GitHub")}";

        TxtRepoSummary.Text = $"已内置 {_config.Online.GitHubRepos.Count} 个精选 GitHub 曲库，一般无需手动管理";
        TxtSubscribedTitle.Text = $"已订阅仓库 ({_config.Online.GitHubRepos.Count})";
        LstRepos.ItemsSource = null;
        LstRepos.ItemsSource = _config.Online.GitHubRepos;
    }

    private void BtnToggleAdvancedRepos_Click(object sender, RoutedEventArgs e)
    {
        _advancedExpanded = !_advancedExpanded;
        PanelAdvancedRepos.Visibility = _advancedExpanded ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleAdvancedRepos.Content = _advancedExpanded ? "收起仓库订阅 ▴" : "高级：管理仓库订阅 ▾";
        ApplyAdaptiveWindowSize();
    }

    private void BtnRestoreCuratedRepos_Click(object sender, RoutedEventArgs e)
    {
        int added = 0;
        foreach (var r in OnlineLibraryConfig.DefaultCuratedGitHubRepos)
        {
            if (!_config.Online.GitHubRepos.Contains(r, StringComparer.OrdinalIgnoreCase))
            {
                _config.Online.GitHubRepos.Add(r);
                added++;
            }
        }
        if (added > 0)
        {
            ConfigStore.Save(_config);
            Changed = true;
            RefreshGitHubUi();
            TxtDialogStatus.Text = $"已补全 {added} 个内置流行/游戏/动漫 MIDI 仓库。";
        }
        else
        {
            TxtDialogStatus.Text = "所有内置精选仓库均已在订阅列表中。";
        }
    }

    private void RefreshCustomSourcesUi()
    {
        LstCustomSources.ItemsSource = null;
        LstCustomSources.ItemsSource = _config.Online.CustomSources;
    }

    private void SwitchTab(int idx)
    {
        _activeTab = idx;
        PanelGitHub.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelCustom.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;

        BtnTabGitHub.Style = (Style)FindResource(idx == 0 ? "PrimaryButton" : "GhostButton");
        BtnTabCustom.Style = (Style)FindResource(idx == 1 ? "PrimaryButton" : "GhostButton");
        ApplyAdaptiveWindowSize();
    }

    private void BtnTabGitHub_Click(object sender, RoutedEventArgs e) => SwitchTab(0);
    private void BtnTabCustom_Click(object sender, RoutedEventArgs e) => SwitchTab(1);

    private void BtnOpenGhTokenPage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/settings/tokens/new?description=SinAutoMidi&scopes=public_repo") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            TxtDialogStatus.Text = $"无法打开浏览器：{ex.Message}";
        }
    }

    private async void BtnGhLogin_Click(object sender, RoutedEventArgs e)
    {
        string token = PwdGhToken.Password.Trim();
        if (string.IsNullOrEmpty(token))
        {
            TxtDialogStatus.Text = "请先粘贴 GitHub Personal Access Token。";
            return;
        }

        BtnGhLogin.IsEnabled = false;
        TxtDialogStatus.Text = "正在验证 GitHub Token...";
        try
        {
            var info = await _onlineService.VerifyGitHubLoginAsync(token);
            _config.Online.EncryptedGitHubToken = CredentialVault.Protect(token);
            _config.Online.GitHubUsername = info.Username;
            ConfigStore.Save(_config);
            Changed = true;
            PwdGhToken.Clear();
            RefreshGitHubUi();
            ApplyAdaptiveWindowSize();
            TxtDialogStatus.Text = $"登录成功！欢迎 @{info.Username}（剩余额度 {info.RateLimitRemaining}/{info.RateLimitTotal}）";
        }
        catch (Exception ex)
        {
            TxtDialogStatus.Text = ex.Message;
        }
        finally
        {
            BtnGhLogin.IsEnabled = true;
        }
    }

    private void BtnGhLogout_Click(object sender, RoutedEventArgs e)
    {
        _config.Online.EncryptedGitHubToken = string.Empty;
        _config.Online.GitHubUsername = string.Empty;
        ConfigStore.Save(_config);
        Changed = true;
        RefreshGitHubUi();
        ApplyAdaptiveWindowSize();
        TxtDialogStatus.Text = "已退出 GitHub 账号。";
    }

    private void BtnAddRepo_Click(object sender, RoutedEventArgs e)
    {
        string repo = TxtAddRepo.Text.Trim().Trim('/');
        if (repo.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            repo = repo["https://github.com/".Length..].Trim('/');
        var parts = repo.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            TxtDialogStatus.Text = "仓库格式应为 owner/repo（例如 GarthTB/Piano-MIDI）。";
            return;
        }
        repo = $"{parts[0]}/{parts[1]}";
        if (!_config.Online.GitHubRepos.Contains(repo, StringComparer.OrdinalIgnoreCase))
        {
            _config.Online.GitHubRepos.Add(repo);
            ConfigStore.Save(_config);
            Changed = true;
            RefreshGitHubUi();
            TxtAddRepo.Clear();
            TxtDialogStatus.Text = $"已订阅仓库：{repo}";
        }
    }

    private void BtnRemoveRepo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string repo)
        {
            _config.Online.GitHubRepos.RemoveAll(r => r.Equals(repo, StringComparison.OrdinalIgnoreCase));
            ConfigStore.Save(_config);
            Changed = true;
            RefreshGitHubUi();
        }
    }

    private void TxtDiscoverRepo_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) BtnDiscoverRepo_Click(sender, e);
    }

    private async void BtnDiscoverRepo_Click(object sender, RoutedEventArgs e)
    {
        BtnDiscoverRepo.IsEnabled = false;
        TxtDialogStatus.Text = "正在搜索 GitHub MIDI 仓库...";
        try
        {
            var found = await _onlineService.SearchGitHubMidiReposAsync(TxtDiscoverRepo.Text);
            LstDiscoveredRepos.ItemsSource = found;
            TxtDialogStatus.Text = $"找到 {found.Count} 个相关 GitHub 仓库，点击右侧 + 即可订阅。";
        }
        catch (Exception ex)
        {
            TxtDialogStatus.Text = ex.Message;
        }
        finally
        {
            BtnDiscoverRepo.IsEnabled = true;
        }
    }

    private void BtnSubscribeDiscovered_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string fullName)
        {
            if (!_config.Online.GitHubRepos.Contains(fullName, StringComparer.OrdinalIgnoreCase))
            {
                _config.Online.GitHubRepos.Add(fullName);
                ConfigStore.Save(_config);
                Changed = true;
                RefreshGitHubUi();
                TxtDialogStatus.Text = $"已订阅仓库：{fullName}";
            }
        }
    }

    private void CmbSrcAuth_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridSrcCreds == null || CmbSrcAuth.SelectedItem is not ComboBoxItem item) return;
        int mode = int.TryParse(item.Tag?.ToString(), out int v) ? v : 0;
        GridSrcCreds.Visibility = mode == 0 ? Visibility.Collapsed : Visibility.Visible;
        LblSrcUser.Visibility = TxtSrcUser.Visibility = mode == 1 ? Visibility.Visible : Visibility.Collapsed;
        LblSrcSecret.Text = mode switch
        {
            1 => "登录密码",
            2 => "Bearer Token",
            3 => "Cookie 值",
            _ => "密钥"
        };
    }

    private void BtnSaveCustomSource_Click(object sender, RoutedEventArgs e)
    {
        string name = TxtSrcName.Text.Trim();
        string url = TxtSrcUrl.Text.Trim();
        if (string.IsNullOrEmpty(name) || (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            TxtDialogStatus.Text = "请输入有效的曲库名称与 http(s):// 索引地址。";
            return;
        }

        var authType = CmbSrcAuth.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out int v)
            ? (OnlineAuthType)v
            : OnlineAuthType.None;

        var src = new CustomOnlineSource
        {
            Name = name,
            IndexUrl = url,
            AuthType = authType,
            Username = TxtSrcUser.Text.Trim(),
            EncryptedSecret = CredentialVault.Protect(PwdSrcSecret.Password.Trim())
        };
        _config.Online.CustomSources.Add(src);
        ConfigStore.Save(_config);
        Changed = true;

        TxtSrcName.Clear();
        TxtSrcUrl.Clear();
        TxtSrcUser.Clear();
        PwdSrcSecret.Clear();
        RefreshCustomSourcesUi();
        TxtDialogStatus.Text = $"已保存自定义在线曲库源：{name}";
    }

    private void BtnDeleteCustomSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            _config.Online.CustomSources.RemoveAll(s => s.Id == id);
            ConfigStore.Save(_config);
            Changed = true;
            RefreshCustomSourcesUi();
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
