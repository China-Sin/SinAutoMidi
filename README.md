# SinAutoMidi

面向 Windows PC 游戏的本地 MIDI 自动弹琴助手（.NET 8 WPF，单文件绿色便携版），专为 **原神 PC（21 键诗琴）** 与 **永劫无间（21 键古筝 / 36 键古筝大师）** 设计，同时支持自定义 36 键方案。

## 主要功能

- **多游戏键位预设 + 自定义映射**
  - 内置 5 套预设：原神 PC 21 键、原神沃雅妮莎 14 键（两行）、永劫无间古筝 21 键、永劫无间古筝大师 36 键（无组合键独立键位）、通用 36 键独立键位。
  - 支持自由编辑和保存自定义键位方案（含 Shift / Ctrl / Alt 组合键）。
- **独立「精确命中率」状态栏与智能移调**
  - 主界面单独一行实时展示当前曲谱在当前游戏键位下的精确命中率（统一支持原音域与八度折返口径）。
  - 命中率低于设定阈值（默认 `85%`，可在设置中自定义 `50%–99%`）时，右侧醒目提示并展示一键 **`⚡ 智能移调`** 与 **`还原原调`** 按钮。
  - 支持在设置中开启「**切歌 / 换键位时低于阈值自动智能移调**」。
- **内置多源全长在线曲库（免费直下 · 22 万+ 可搜规模）**
  - 聚合 Chimomo 云端曲库、**社区琴谱库（1.68 万+ 首华语流行/动漫/游戏 `.skysheet` 直下直弹）**、Lyre 玩家共享库、POP909 华语流行钢琴库、GitHub 精选 35+ 曲库（含 250 首中文流行语料库）+ 全站实时搜库、VGMusic、BitMidi（11 万+）、Internet Archive 开放 MIDI 典藏（10 万+）、Midis101、MidiWorld，支持 12 位华语热门歌手代表作自动扩展搜索与翻页浏览。
  - 本地曲库支持万级曲谱流畅管理（`BulkObservableCollection` 批量刷新 + WPF 回收虚拟化 + 搜索防抖 + 多核并行元数据索引缓存）。
- **多格式曲谱原生兼容（MIDI + 社区琴谱 + PDF / MusicXML）**
  - 原生直读社区流行琴谱 **`.skysheet` / `.genshinsheet` / `.json`**（兼容 Sky Studio / Genshin Music Nightly 经典 `songNotes`、v2+ `columns` / `notes` 编曲谱及 ToneJS MidiJSON），自动按声部分轨，支持目录监听、拖拽导入与浏览器下载自动入库。
  - 支持导入高清五线谱 `.pdf` / `.png` / `.jpg` 及 `.mxl` / `.musicxml` 文件，自动拆分左右手双轨并转换入库；内置开源五线谱识谱引擎 Audiveris 5.11.0 离线集成（软件内一键自动下载便携版，无需安装 Java）。
- **精细演奏控制 & 零依赖本地试听**
  - 多轨 MIDI 解析（含 CC64 延音踏板、曲中变速、单轨宽音域钢琴自动分左右手、一键「仅主旋律」/「非鼓轨」）。
  - 内置零依赖本地 MIDI 试听（直接调用系统内置音源），支持在桌面实时试听**映射效果（当前键位+移调）**或**原曲音高**，无需切入游戏即可试听调音。
  - 播放倍速、升降移调、八度偏移、音轨勾选均支持**演奏中实时无缝生效**，并按「曲谱 + 键位方案」独立记忆配置。
  - 支持 **A-B 区间循环**、防游戏吞键「和弦微错峰」、拟人化时值微扰、同键重按间隔微调、开弹倒计时、短按弹拨/跟随延音、超音域八度折返/吸附/忽略。
  - 全局热键控制、急停释放全部按键、置顶迷你悬浮条、深色/浅色主题、异步元数据缓存高速曲库与 WebDAV 云同步。

## 下载与运行

前往 [Releases](https://github.com/China-Sin/SinAutoMidi/releases) 下载 `SinAutoMidi.exe`（轻量单文件版，约 0.7 MB）：

1. 运行环境：Windows 10 / 11 (x64)，需已安装 [.NET 8.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)。
2. 双击运行 `SinAutoMidi.exe`（程序默认请求管理员权限，确保按键可稳定送达提权运行的游戏窗口）。
3. 首次使用「**PDF转MIDI**」功能时，可按窗口引导一键下载便携版开源识谱引擎 Audiveris 5.11.0（无需单独安装 Java）。
4. 所有配置文件、收藏夹与下载曲谱均保存在程序同级 `Data/` 目录中，绿色免安装。

## 本地构建与测试

```powershell
# 编译 Release
dotnet build MidiAutoPlayer.csproj -c Release

# 运行本地单元测试（--unit 跳过外网在线源集成测试，避免触发 GitHub 匿名限流）
dotnet run --project Tests/MidiAutoPlayer.Tests/MidiAutoPlayer.Tests.csproj -c Release -- --unit

# 发布轻量单文件 EXE
dotnet publish MidiAutoPlayer.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o publish
```

## 免责声明

本工具仅用于单人休闲弹琴演奏与 MIDI 乐谱学习辅助，不会修改或注入游戏内存，请遵守对应游戏的用户协议。
