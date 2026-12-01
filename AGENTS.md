# SinAutoMidi 开发与发布规范

每次修改本项目的代码、界面或配置并验证通过后，**必须**依次完成以下交付步骤（不要只停留在 `dotnet build`）：

1. **发布最新 EXE 到 `publish/`**：
   - 如 `SinAutoMidi.exe` 正在运行，先结束旧进程。
   - 根据改动范围递增 `MidiAutoPlayer.csproj` 中的 `<Version>`（如 bugfix 升修订号，新功能升次版本号）。
   - 执行单文件发布（保留 `publish/Data` 与 `publish/Tools`）：
     ```powershell
     dotnet publish MidiAutoPlayer.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
     ```
2. **推送代码到 GitHub**：
   - 将源码改动 `git add`、`git commit` 并 `git push origin main`。
3. **同步更新 GitHub Releases**：
   - 使用 `gh release create v<Version> publish/SinAutoMidi.exe --title "SinAutoMidi v<Version>" --notes "..."` 创建对应版本的 Release 并上传最新的 `SinAutoMidi.exe`（附带 SHA-256 校验值与更新说明）。
