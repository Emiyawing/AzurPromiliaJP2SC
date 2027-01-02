# 《蓝色星原：旅谣》日服简体中文补丁

简体中文 | [繁體中文](README.zh-Hant.md) | [日本語](README.ja.md)

把《蓝色星原：旅谣》**日服 PC 版**的文字和字体换成简体中文。译文取自国服官方简体中文，语音、图片和视频保持日服原样。

> [!WARNING]
> 这是玩家自制的非官方工具。它会修改本机的游戏资源文件，可能违反游戏的服务条款，**有封号风险，请自行承担**。

![工具界面](docs/screenshot.png)

## 下载

到 [Releases](https://github.com/Emiyawing/AzurPromiliaJP2SC/releases) 下载，免费，不需要注册账号。

| 文件 | 内容 | 适合谁 |
| --- | --- | --- |
| `AzurPromiliaJP2SC-…-Full-SC….zip` | 工具 + 语言包 | **一般玩家下载这个** |
| `AzurPromiliaJP2SC-…-ToolOnly.zip` | 只有工具 | 电脑上装着国服，想自己生成语言包的人 |

需要 64 位的 Windows 10 或 11，以及 [.NET 8 桌面运行时（x64）](https://dotnet.microsoft.com/zh-cn/download/dotnet/8.0)。电脑上没有的话，打开工具时会提示下载。

## 使用

1. 把压缩包完整解压到一个单独的文件夹，`LanguagePack` 文件夹要和 exe 放在一起。
2. 退出游戏和启动器，包括右下角的托盘图标。
3. 打开 `AzurPromiliaJP2SC.exe`。工具会自动找日服游戏文件夹，没找到就点「浏览…」选 `AZUPRO_JP`。
4. 点「套用简体中文」，看到「已经换成简体中文」就可以启动游戏了。

想换回日文，同样先退出游戏和启动器，再点「还原日文原版」。

**请保留工具旁边的 `Backup` 文件夹**，里面是日文原版文件，还原时要用。

## 游戏更新以后

更新会把一部分文件换成新的，文字可能变回日文。退出游戏和启动器，重新点一次「套用简体中文」就行，旧备份由工具处理。遇到大版本更新，先还原再更新最稳妥。

更新带来的新内容要等语言包也更新后才有中文，在那之前显示日文。新语言包会发布在 Releases：下载新的 Full 压缩包，用里面的 `LanguagePack` 换掉旧的，再套用一次。

## 常见问题

**打开 exe 时，Windows 提示「已保护你的电脑」**

程序没有代码签名，所以会有这个提示。点「更多信息」→「仍要运行」。不放心的话，可以核对发布页上的 SHA-256，或者自己从源码构建。

**提示已经装着别的汉化补丁**

先用原来的汉化工具还原成日文原版，再套用本补丁。如果之前装的就是本补丁，把新压缩包解压到原来的文件夹并覆盖，`Backup` 还在，直接套用就行。

**`Backup` 文件夹删掉了，怎么换回日文**

改过的文件大小和 CRC32 都与原版一样，启动器的修复功能不一定能发现。最可靠的办法是重新安装游戏。

**哪些内容还是日文**

语音、图片和视频里的日文不变，公告这类从网上读取的内容也不变。

**支持手机版吗**

不支持，只支持 PC 版。

## 它改了什么

- 一共改 11 个文件：文字表、字符串池、启动文案、界面文字和字体。只改文件，不读取也不注入游戏进程。
- 改过的 `.r` 资源包大小不变，整包和分段的 CRC32 都与官方清单一致；`resources.assets` 大小不变。清单和 exe 不改。
- 字体用的是日服客户端自带的 MiSans 和思源宋体，发布包里不含字体。原来的位置放不下的生僻字，由游戏自己的备用字体显示。
- 日服资源版本 36941668 里有文字的 183,826 行，全部有对应的简体中文。国服没有的日服内容（Yostar 的邮件、充值说明等）由本项目补译。
- 动手前先备份并核对 SHA-256，中途出错会自动换回原版。

## 自己生成语言包

电脑上装着国服的话，在工具里展开「用自己电脑上的国服客户端生成语言包」，选国服文件夹，点「生成语言包」。国服文件只读取，不会改动。

没装国服也可以用命令行工具从国服更新服务器生成，大约要下载 320 MB：

```powershell
# 国服资源版本号要写实际的数字
dotnet run --project tools/Cli -c Release -- pack-cdn 36930472 LanguagePack

# 列出语言包还没有覆盖的日文（请在日文原版上运行）
dotnet run --project tools/Cli -c Release -- coverage LanguagePack "日服游戏文件夹"
```

## 从源码构建

需要 .NET 8 SDK。

```powershell
dotnet publish AzurPromiliaJP2SC.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

生成的 `publish\AzurPromiliaJP2SC.exe` 和语言包放在一起就能用。

## 致谢

- [idiotbaka/AzurPromiliaJP2TC](https://github.com/idiotbaka/AzurPromiliaJP2TC)：本项目从它分叉而来，资源解包、等大小重打包和 CRC32 配平都来自原项目。想要繁体中文请用原项目。
- [Azur-Promilia-Chinese-Translation-Script](https://github.com/xiayuan0817/Azur-Promilia-Chinese-Translation-Script)：原项目参考的资源结构研究。
- [longer-sausage/ok-ap](https://github.com/longer-sausage/ok-ap)、[promilia.wiki](https://promilia.wiki/)：国服更新服务器的读取方法和版本信息。

## 授权

代码以 [MIT License](LICENSE) 发布，第三方内容见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

游戏的文字、字体、图片等内容归开发商与发行商所有，不在 MIT 授权范围内。仓库里不含语言包；发布页的语言包包含国服官方文字，仅供玩家学习交流，权利人提出要求就会移除。
