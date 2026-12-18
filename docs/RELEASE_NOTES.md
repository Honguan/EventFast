# EventFast v1.3.1

## 修正

- 事件內容區太小，一次只看得到幾行。
  - 移除詳細區標題列，複製與搜尋按鈕移到分頁同一排。
  - 問題列表與詳細區的高度比例改為 2:3。
  - 群組只有 1 筆事件時隱藏發生紀錄清單，內容佔滿整個寬度；2 筆以上才顯示清單。
- 「使用搜尋引擎查詢可能原因」按鈕文字縮短為「搜尋原因」，完整說明在滑鼠提示。

## English

- Fixed the event content area being too small to read.
  - Removed the details title row; copy and search buttons now share the tab row.
  - The problem list and the details pane split the height 2:3.
  - The occurrence list is hidden for single-event groups, so the content uses the full width.
- The cause-search button is now labelled "Search causes"; the full text is in its tooltip.

## 下載與驗證 / Download and verification

`EventFast-v1.3.1-win-x64.exe`：Windows 10／11 x64，單檔 self-contained，不需安裝 .NET。
以同頁 `.sha256` 檔案核對下載檔雜湊。

驗證涵蓋 Release 建置、一般／原生整合／UI／Excel 測試，以及中英文三種視窗尺寸的離屏截圖版面檢查。
完整 Windows／DPI 矩陣與百萬筆匯出壓力測試不在本次驗證範圍。
