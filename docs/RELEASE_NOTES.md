# EventFast v1.3.0

## 新增與改善

- 詳細區改為左右並排：左側發生紀錄、右側事件內容。選取問題或發生紀錄即顯示內容，不需再切換分頁或雙擊。
- 事件內容把訊息排在最前面，接著事件資訊，最後是問題摘要。
- 複製與搜尋按鈕移到詳細區標題列，內容可視範圍變大。
- 分頁改為底線樣式並移除多餘框線；未選取問題時顯示提示。
- 視窗高度較小時更早收合快捷條件，保留更多空間給列表與內容。

## 變更

- 發生紀錄清單只顯示時間與等級；Channel 與 Record ID 改在事件內容的「事件資訊」區段。
- 「複製完整內容」的文字順序隨之調整（訊息在前）。

## English

- The details pane shows the occurrence list and the event content side by side. Selecting a problem or an occurrence shows its content at once; no tab switch or double-click.
- Event content starts with the message, followed by event information and the problem summary.
- Copy and search buttons moved to the details header; tabs use a flat underline style; an empty-state hint appears when nothing is selected.
- Quick filters collapse earlier on short windows.
- The occurrence list shows time and severity only; channel and record ID are in the event information section.

## 下載與驗證 / Download and verification

`EventFast-v1.3.0-win-x64.exe`：Windows 10／11 x64，單檔 self-contained，不需安裝 .NET。
以同頁 `.sha256` 檔案核對下載檔雜湊。

驗證涵蓋 Release 建置、一般／原生整合／UI／Excel 測試，以及中英文三種視窗尺寸的離屏截圖版面檢查。
完整 Windows／DPI 矩陣與百萬筆匯出壓力測試不在本次驗證範圍。
