# EventFast v1.5.0

## 問題分組

- 同一個程式的當機、沒有回應，以及同類磁碟錯誤，現在會合併成一個問題並正確計數。先前因程序識別碼、時間與二進位資料不同，幾乎每筆都自成一組。
- 輸入關鍵字不再改變分組結果。

## 效能

- 匯出 Excel 時，分散的事件改為一次讀取。開發機上約 1,370 筆的讀取時間由 17 秒降為約 1 秒。
- 選取大量問題後切換排序不再卡住。
- 切換資料來源時釋放先前 EVTX 檔的暫存。v1.4.0 說明中「記憶體不再持續增加」並未涵蓋這個情況。

## 操作

- 重新整理與再次搜尋會保留正在看的事件、欄位排序與鍵盤焦點；新結果完成前，舊結果留在畫面上。
- 快捷條件與搜尋文字一起套用；再按一次啟用中的快捷條件即可取消。
- 內容尋找會以黃底標示找到的文字。（修正 v1.4.0：先前看不到標示）
- 拖曳後的分隔線位置會記住。（修正 v1.4.0：先前不會還原）
- .evtx 可拖放到視窗任何位置，包括搜尋框與內容區。
- 問題列表按 Enter 會移到事件內容；雙擊不再換成別筆事件。
- 尋找列開著時，Esc 先關閉尋找列，不會清除正在看的事件。
- 依等級欄排序時按嚴重程度，不再按字母。

## 讀取與匯出

- 損壞的 EVTX 檔會盡量讀出其餘事件，並提示部分事件無法讀取。
- 負數或大於 65535 的數字（例如錯誤碼 -1032）當成關鍵字搜尋。
- 等級 0 的事件顯示為「資訊」，不再是「未知」。
- 「程式崩潰」快捷條件加入程式沒有回應（Application Hang 1002）。
- Excel 問題摘要新增「摘要」欄，並依畫面上的順序匯出；合併多台電腦的 EVTX 檔時，會以來源與電腦名稱區分相同記錄識別碼的事件。

## 隱私

- 「搜尋原因」送出前會移除使用者名稱、電腦名稱、使用者資料夾、帳號 SID 與 GUID。先前版本會將這些內容一併送到 Google。查詢仍包含最多 180 字的事件訊息。

## 顯示與無障礙

- 支援不同縮放比例的多螢幕；深色高對比主題下維持可讀的淺色配色；摘要文字提高對比；螢幕閱讀器會讀出問題名稱、次數與時間。

## English

- Grouping: repeated crashes and hangs of one program, and similar disk errors, now form one problem with a correct count. Typing a keyword no longer changes the groups.
- Faster: exporting scattered events reads the log once (about 17 s to 1 s for 1,370 events on the development PC); sorting with thousands of selected problems no longer freezes; a closed EVTX file's memory is released.
- Workflow: refreshing keeps the event being read, the column sort and keyboard focus; quick filters combine with the search text and turn off with a second click; find marks its match; a dragged divider position is remembered; an EVTX file can be dropped anywhere in the window; Enter moves to the event content.
- Reading and export: damaged EVTX files show the events that can still be read, with a warning; error codes such as -1032 are searched as text; level 0 events are shown as Information; the crash filter includes hung applications; the Excel problem sheet has a Summary column and follows the on-screen order.
- Privacy: Search causes now removes the user name, computer names, user folders, account SIDs and GUIDs before opening Google. Earlier versions sent them.
- Display: per-monitor DPI, a readable palette under dark contrast themes, higher summary contrast, and useful screen reader names for rows.
- License: EventFast is now available under the MIT License.

## 授權

EventFast 改以 MIT 授權釋出。

## 下載與驗證 / Download and verification

`EventFast-v1.5.0-win-x64.exe`：Windows 10／11 x64，單檔 self-contained，不需安裝 .NET。
以同頁 `.sha256` 檔案核對下載檔雜湊。

驗證涵蓋 Release 建置、一般／原生整合／UI／Excel 測試，以及中英文三種視窗尺寸的離屏截圖版面檢查。
多螢幕混合縮放、實際高對比主題與螢幕閱讀器尚未實機驗證；百萬筆匯出壓力測試不在本次驗證範圍。
