# EventFast v1.4.0

## 新增

- 「展開內容」按鈕：暫時收起篩選區與問題列表，只看事件內容；Esc 或再按一次還原。
- 焦點在事件內容時，Ctrl+F 開啟尋找列（Enter 下一個、Shift+Enter 上一個）；Ctrl+滾輪或 Ctrl +／− 調整字級，Ctrl+0 還原。
- 記住視窗大小、最大化狀態與分隔線位置；啟動時視窗不會超出螢幕可用範圍。

## 修正

- 本機記錄每次搜尋都重新讀取，不再於 2 分鐘內顯示舊結果；EVTX 檔的暫存會清除過期資料，記憶體不再持續增加。
- 單一事件內容解析失敗（例如含控制字元）不再讓整個記錄檔的結果消失。
- 合併的 EVTX 檔以 Record ID 加記錄檔與來源讀取內容，不會顯示成其他事件。
- Kernel-Power 41 依停止代碼（BugcheckCode）分組。
- 匯出超過 Excel 列數上限時，在選擇存檔位置前就提示。
- 多選問題後切換排序不再對每個問題各載入一次內容。
- 下拉選單或日期選擇器開著時，Esc 只關閉它，不會清除問題選取。
- 發生紀錄清單會捲動到選取的最新一筆。
- 詳細區按鈕移到分頁列右側並可換行，視窗較窄時不再蓋住分頁。
- 藍色按鈕的鍵盤焦點框改為深藍色，看得出焦點位置。

## 用詞

- 「群組事件」改為「發生紀錄」；中文介面統一使用「來源」、「記錄檔」、「電腦」、「記錄識別碼」；預設排序改名為「嚴重度優先」。
- 英文介面的 Source 欄位改為 Provider，與篩選與排序一致；問題列表與 XML 樹加上螢幕閱讀器名稱。

## English

- New: an Expand button shows only the event content (Esc restores); Ctrl+F finds text in the content; Ctrl+wheel or Ctrl +/− zooms it; window and pane sizes are remembered and the window fits the screen's work area.
- Fixed: live logs are re-read on every search, and the EVTX cache drops expired results; one unreadable event no longer empties its channel; merged EVTX content lookups also match channel and provider; Kernel-Power 41 groups by bug-check code; the Excel row limit is checked before the save dialog; sorting a multi-selection loads details once; Esc closes an open drop-down instead of clearing the selection; the selected occurrence scrolls into view; detail buttons wrap instead of covering the tabs; keyboard focus is visible on blue buttons.
- Wording: "Group Events" is now "Occurrences", and the Source column is now Provider.

## 下載與驗證 / Download and verification

`EventFast-v1.4.0-win-x64.exe`：Windows 10／11 x64，單檔 self-contained，不需安裝 .NET。
以同頁 `.sha256` 檔案核對下載檔雜湊。

驗證涵蓋 Release 建置、一般／原生整合／UI／Excel 測試，以及中英文三種視窗尺寸的離屏截圖版面檢查。
完整 Windows／DPI 矩陣與百萬筆匯出壓力測試不在本次驗證範圍。
