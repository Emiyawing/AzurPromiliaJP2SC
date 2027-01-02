# 《藍色星原：旅謠》日服簡體中文補丁

[简体中文](README.md) | 繁體中文 | [日本語](README.ja.md)

把《藍色星原：旅謠》**日服 PC 版**的文字與字型換成簡體中文。譯文取自中國大陸服官方簡體中文，語音、圖片與影片維持日服原樣。

想要**繁體中文**的話，請使用原專案 [idiotbaka/AzurPromiliaJP2TC](https://github.com/idiotbaka/AzurPromiliaJP2TC)。

> [!WARNING]
> 這是玩家自製的非官方工具。它會修改本機的遊戲資源檔，可能違反遊戲的服務條款，**有封號風險，請自行承擔**。

![工具介面](docs/screenshot.png)

## 下載

到 [Releases](https://github.com/Emiyawing/AzurPromiliaJP2SC/releases) 下載，免費，不需要註冊帳號。

| 檔案 | 內容 | 適合對象 |
| --- | --- | --- |
| `AzurPromiliaJP2SC-…-Full-SC….zip` | 工具 + 語言包 | **一般玩家下載這個** |
| `AzurPromiliaJP2SC-…-ToolOnly.zip` | 只有工具 | 電腦上裝有大陸服，想自行產生語言包的人 |

需要 64 位元的 Windows 10 或 11，以及 [.NET 8 桌面執行階段（x64）](https://dotnet.microsoft.com/zh-tw/download/dotnet/8.0)。電腦上沒有的話，開啟工具時會提示下載。

## 使用方式

工具介面是簡體中文，以下按鈕名稱照介面原文書寫。

1. 把壓縮檔完整解壓縮到一個獨立的資料夾，`LanguagePack` 資料夾要和 exe 放在一起。
2. 結束遊戲與啟動器，包含右下角的系統匣圖示。
3. 開啟 `AzurPromiliaJP2SC.exe`。工具會自動尋找日服遊戲資料夾，沒找到就按「浏览…」選取 `AZUPRO_JP`。
4. 按「套用简体中文」，看到「已经换成简体中文」就可以啟動遊戲了。

想換回日文，同樣先結束遊戲與啟動器，再按「还原日文原版」。

**請保留工具旁邊的 `Backup` 資料夾**，裡面是日文原版檔案，還原時會用到。

## 遊戲更新之後

更新會把一部分檔案換成新的，文字可能變回日文。結束遊戲與啟動器，重新按一次「套用简体中文」即可，舊備份由工具處理。遇到大型改版，先還原再更新最穩妥。

更新帶來的新內容要等語言包也更新後才有中文，在那之前顯示日文。新語言包會發佈在 Releases：下載新的 Full 壓縮檔，用裡面的 `LanguagePack` 換掉舊的，再套用一次。

## 常見問題

**開啟 exe 時，Windows 提示「已保護您的電腦」**

程式沒有程式碼簽章，所以會出現這個提示。按「其他資訊」→「仍要執行」。不放心的話，可以核對發佈頁上的 SHA-256，或自行從原始碼建置。

**提示已經裝了別的中文化補丁**

先用原本的工具還原成日文原版，再套用本補丁。如果之前裝的就是本補丁，把新壓縮檔解壓縮到原來的資料夾並覆蓋，`Backup` 還在，直接套用即可。

**`Backup` 資料夾刪掉了，怎麼換回日文**

改過的檔案大小與 CRC32 都和原版相同，啟動器的修復功能不一定能發現。最可靠的辦法是重新安裝遊戲。

**哪些內容還是日文**

語音、圖片與影片裡的日文不變，公告這類從網路讀取的內容也不變。

**支援手機版嗎**

不支援，只支援 PC 版。

## 它改了什麼

- 一共改 11 個檔案：文字表、字串池、啟動文案、介面文字與字型。只改檔案，不讀取也不注入遊戲程序。
- 改過的 `.r` 資源封包大小不變，整包與分段的 CRC32 都與官方清單一致；`resources.assets` 大小不變。清單與 exe 不改。
- 字型用的是日服主程式內附的 MiSans 與思源宋體，發佈檔裡不含字型。原本位置放不下的罕用字，由遊戲自己的備用字型顯示。
- 日服資源版本 36941668 裡有文字的 183,826 行，全部有對應的簡體中文。大陸服沒有的日服內容（Yostar 的郵件、儲值說明等）由本專案補譯。
- 動手前先備份並核對 SHA-256，中途出錯會自動換回原版。

## 自行產生語言包

電腦上裝有大陸服的話，在工具裡展開「用自己电脑上的国服客户端生成语言包」，選取大陸服資料夾，按「生成语言包」。大陸服檔案只會讀取，不會改動。

沒裝大陸服也可以用命令列工具從大陸服更新伺服器產生，大約要下載 320 MB：

```powershell
# 大陸服資源版本號要寫實際的數字
dotnet run --project tools/Cli -c Release -- pack-cdn 36930472 LanguagePack

# 列出語言包還沒涵蓋的日文（請在日文原版上執行）
dotnet run --project tools/Cli -c Release -- coverage LanguagePack "日服遊戲資料夾"
```

## 從原始碼建置

需要 .NET 8 SDK。

```powershell
dotnet publish AzurPromiliaJP2SC.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

產生的 `publish\AzurPromiliaJP2SC.exe` 和語言包放在一起就能用。

## 致謝

- [idiotbaka/AzurPromiliaJP2TC](https://github.com/idiotbaka/AzurPromiliaJP2TC)：本專案由它分支而來，資源解包、等大小重打包與 CRC32 配平都來自原專案。
- [Azur-Promilia-Chinese-Translation-Script](https://github.com/xiayuan0817/Azur-Promilia-Chinese-Translation-Script)：原專案參考的資源結構研究。
- [longer-sausage/ok-ap](https://github.com/longer-sausage/ok-ap)、[promilia.wiki](https://promilia.wiki/)：大陸服更新伺服器的讀取方法與版本資訊。

## 授權

程式碼以 [MIT License](LICENSE) 發佈，第三方內容見 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

遊戲的文字、字型、圖片等內容歸開發商與發行商所有，不在 MIT 授權範圍內。倉庫裡不含語言包；發佈頁的語言包包含大陸服官方文字，僅供玩家學習交流，權利人提出要求就會移除。
