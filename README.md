# BackgroundSaver

gogh mod：**窗口不在前台时省资源** —— 帧率→3、URP renderScale 0.25、MSAA→1、阴影→0、mipmap→2，5 秒后释放内存；回到前台立即还原。

- 配置：`UserData\MelonPreferences.cfg` 的 `[BackgroundSaver]`（Enabled / HiddenFps / HiddenRenderScale / ReleaseMemory / VerboseLog …）
- 安装：`BackgroundSaver.dll` → `<gogh>\Mods\`（MelonLoader 0.7.x）
- 构建：`dotnet build -c Release -p:GameDir="<gogh 安装目录>"`

文件：`BackgroundSaverMod.cs` · `BackgroundSaver.csproj`
