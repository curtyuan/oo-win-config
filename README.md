# oo-win-config

`oo-win-config` 是一個 Windows 設定檔備份工具。

它的目標很直接：把常用軟體的設定檔用明確的 profile 定義起來，讓備份、查看版本、還原、丟到垃圾桶這些動作都能在同一個介面完成。

目前是 WPF / .NET 8 桌面程式。資料不是放進資料庫，也不是用 Git 管理；snapshot 以資料夾和 `manifest.json` 存在檔案系統裡。

## 目前能做什麼

- 從 `data/profiles/*.json` 載入軟體設定檔定義。
- 針對單一 config item 建立備份。
- 勾選多個 profile 後批次備份，批次備份會標成 `batch`。
- 查看 snapshot map。
- 用 map 選擇 snapshot，並依 `manual` / `batch` 篩選。
- 刪除 snapshot 時不直接刪檔，而是移到 `data/trash/`。
- 從每個 config item card 直接還原最新備份。
- 還原前會詢問是否先把目前設定再備份一次。
- 如果完全沒有可用備份，會提示先建立一份 `manual` backup。
- 右鍵 snapshot card 可以用 Explorer 開啟對應資料夾。
- 比較兩份 snapshot，或選擇儲存的 snapshot 與目前勾選的 config items 比較。
- 比較畫面顯示檔案新增／刪除／修改、文字逐行差異和左右捲動同步。
- 每份 snapshot 有 `comment.txt` 註解，可在 snapshot map 側欄查看和編輯。
- 在 `Remote` tab 透過 SSH 連線、判斷 Linux / Windows，並把 Linux 上的設定收集回本機。
- 在獨立的 `SSH Config` tab 管理 SSH config source 和 `Host` blocks。
- SSH config 支援多個檔案來源、Host card 編輯、新增/複製/延後刪除，以及寫回前建立備份。

## 介面

Backup 頁是主要工作區。左側是軟體 profile，右側是選中 profile 的 config items。

![Backup page](doc/assets/readme/backup.png)

Snapshot map 用時間線看同一個 profile 的備份版本。右側 sidebar 放 actions 和 filter。

![Snapshot map](doc/assets/readme/snapshot-map.png)

`SSH Config` tab 獨立管理 SSH 設定檔；remote profile backup 和遠端檔案操作不在這個 tab。

## Remote 收集

在 `Remote` tab 選一個 SSH config 裡的 `Host`，按 `Connect`，確認要收集的項目後按 `Collect checked profiles`。

- 使用 Windows 內建的 `ssh.exe`，只支援 key 或 ssh-agent 登入，不支援輸入密碼。
- 不會自動信任主機金鑰；第一次連線請先在終端機執行 `ssh <host>`。
- Linux profile 定義在 `data/remote-profiles/`：tmux、Guake + 系統快捷鍵（XFCE / GNOME）、zsh、vim / Neovim、nnn。
- Windows 主機目前只做辨識，還沒有可收集的 profile。
- 遠端只讀取；打包用的暫存目錄會在結束時刪除。
- plugin 管理器下載的內容（例如 `~/.tmux/plugins`）不收集。超過 8 MB 的檔案略過；指向目錄的 symlink 只記錄目標。略過項目列在 snapshot 的 `collection-notes.txt`。
- 收集到的內容可能含有你寫在設定檔裡的敏感資訊，分享前請先檢查。

結果和本機 snapshot 同樣格式，存在：

```text
data/backups/_remote/{host}/{profileId}/{snapshotId}/
```

收集到的 snapshot 可在 snapshot map 右上切到 `Remote` 查看、比較、編輯註解和丟進垃圾桶。註解第一行是遠端機器名稱。

### 寫回遠端

選一個 Linux profile 按 `Restore to host...`，選 snapshot（可以是別台主機收集的），畫面會先列出會新增和修改的檔案。確認後可選擇先備份遠端現況再寫入。

- 只新增和覆寫，不會刪除遠端多出來的檔案。
- 有任何要覆寫的檔案無法先備份時，整次不寫入。
- dconf 項目（Guake、GNOME 快捷鍵）會先重設該路徑再載入 snapshot 的內容。
- XFCE 快捷鍵要登出桌面再登入才會生效。

## 資料結構

Profile 定義放在：

```text
data/profiles/
```

每個 snapshot 會開自己的資料夾：

```text
data/backups/{profileId}/{snapshotId}/
  manifest.json
  ...copied config files
```

Trash 目前分成 general / remote scope：

```text
data/trash/general/{profileId}/{snapshotId}/
data/trash/remote/{profileId}/{snapshotId}/
```

`manifest.json` 是 snapshot map 和還原功能讀取的主要資料來源。

## Profile

目前 repo 內已有幾個 profile：

- Double Commander
- Komorebi + Yasb + AHK
- psmux
- qutebrowser
- Tabby
- VS Code shortcuts（只收 `keybindings.json`）
- WezTerm
- Yazi

每個 profile 會定義 config item 的來源路徑和備份內的相對路徑，例如：

```json
{
  "id": "doublecmd",
  "name": "Double Commander",
  "configItems": [
    {
      "id": "shortcuts",
      "name": "Keyboard shortcuts",
      "kind": "file",
      "defaultSourcePath": "{AppData}/doublecmd/shortcuts.scf",
      "backupPath": "doublecmd/shortcuts.scf",
      "required": true
    }
  ]
}
```

支援的路徑 token 目前包含：

- `{AppData}`
- `{LocalAppData}`
- `{UserProfile}`
- `{ProgramFiles}`
- `{Startup}`
- `{CommonStartup}`

## Build

開發 build：

```powershell
dotnet build oo-win-config.sln
```

輸出位置：

```text
src/OoWinConfig/bin/Debug/net8.0-windows/
```

Publish（預設輸出在 `src/OoWinConfig/bin/Release/net8.0-windows/publish/`）：

```powershell
dotnet publish src/OoWinConfig/OoWinConfig.csproj -c Release
```

`bin/`、`obj/`、`artifacts/` 都是可以隨時刪除重建的建置輸出，不要把日常使用的程式和備份放在裡面。

## 安裝與日常使用

安裝位置是使用者的 `%LOCALAPPDATA%\Programs\oo-win-config\`。從原始碼安裝或更新（先關掉 app）：

```powershell
dotnet publish src/OoWinConfig/OoWinConfig.csproj -c Release -o "$env:LOCALAPPDATA\Programs\oo-win-config"
```

備份和設定存在 exe 旁邊的 `data/`，更新會保留它們；刪掉整個資料夾會連備份一起刪掉。

## Release Package

產生 GitHub Release 用的 zip：

```powershell
scripts/package-release.ps1
```

預設會輸出：

```text
artifacts/oo-win-config.zip
```

這個 zip 會包含程式檔與內建 `data/profiles/`，但不包含使用者資料：

```text
data/backups/
data/trash/
data/settings/
data/debug/
```

## Update From Latest Release

用 latest release 固定連結安裝或更新。預設是上面的安裝位置，其他資料夾用 `-InstallDirectory` 指定：

```powershell
scripts/update-latest.ps1
```

預設下載：

```text
https://github.com/curtyuan/oo-win-config/releases/latest/download/oo-win-config.zip
```

更新時會覆蓋程式檔與 `data/profiles/`，但保留：

```text
data/backups/
data/trash/
data/settings/
data/debug/
```

`scripts/` 是專案的一部分，會進 Git；`bin/`、`obj/`、`artifacts/` 不進 Git。

## Visual Smoke Capture

程式內有一個開發用的截圖 hook，用來快速檢查 UI 是否能正常載入。

```powershell
src/OoWinConfig/bin/Debug/net8.0-windows/OoWinConfig.exe --capture-ui --exit-after-capture
```

指定 Snapshot map：

```powershell
src/OoWinConfig/bin/Debug/net8.0-windows/OoWinConfig.exe --capture-ui --view snapshot-map --exit-after-capture
```

截圖會輸出到：

```text
src/OoWinConfig/bin/Debug/net8.0-windows/data/debug/screenshots/
```

這個資料夾不進 Git。

## 還沒完成的部分

- Remote 目前只支援 Linux 的收集和寫回；Windows 遠端 profile 尚未實作。
- SSH Config 尚未支援自動展開 `Include` 檔案，included files 需另外加入為 config source。
- 比較功能是唯讀預覽；二進位、不支援的編碼與超過預覽限制的檔案顯示摘要。
- Theme 設定目前有入口，還沒整理成完整可切換的 theme resource 系統。
- Trash 裡的 snapshot 目前只能查看，沒有一鍵還原。
