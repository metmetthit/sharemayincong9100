# Hướng dẫn test bản thử PrinterTool (x64)

Chép cả thư mục `PrinterTool_test` (gồm `PrinterTool.exe`, `drivers.json`, thư mục `Drivers`) sang máy cần test. Chạy `PrinterTool.exe` (tự xin quyền Admin).
Ghi lại kết quả từng mục (ĐẠT / LỖI + chụp màn hình ô log). Log đầy đủ: `C:\ProgramData\PrinterTool\logs\`.

## A. Cài Driver 1 chạm (tab "Cài Driver")
1. Bỏ driver vào `Drivers\<Hãng>\<Model>\` (thư mục có file .inf, đã giải nén). Riêng LBP2900: bỏ bộ driver x64 Canon đã giải nén.
2. Máy in CHƯA có driver → cắm USB → chờ 5–60 giây: tool tự hiện thiết bị, tự cài, set A4, in trang thử.
3. Kiểm tra: mở Word → Ctrl+P → máy in mới → khổ giấy mặc định là **A4**.
4. Máy in bill/tem (nếu có): cài xong khổ giấy **giữ nguyên**, không bị đổi A4.

## B. Máy chủ (máy có máy in USB) — tab "Máy chủ (phát IP)"
0. **Trên máy dev của bạn**: script cũ `C:\ProgramData\PrinterIP\PrinterTool.ps1` (chạy bởi Task Scheduler tên `PrinterIP_9100`) đang chiếm cổng 9100. Tắt bằng PowerShell (Run as Administrator):
   `Stop-ScheduledTask -TaskName PrinterIP_9100; Disable-ScheduledTask -TaskName PrinterIP_9100` rồi tắt tiến trình powershell đang chạy script đó (hoặc khởi động lại máy). Bật lại: `Enable-ScheduledTask -TaskName PrinterIP_9100`.
1. Tick máy in cần phát, để cổng gợi ý (9100, 9101…), cột "Chế độ" để **Tự động** → "Bật phát máy in".
   - Tự động: driver kiểu XPS (vd HP M15w) → đi "trung chuyển"; driver có bộ giao tiếp riêng (Canon LBP, Epson…) → "hàng đợi gốc". Nếu một máy in không ra giấy qua mạng → đổi tay sang chế độ còn lại rồi thử lại, và báo cho Claude.
   - Tool sẽ tạo thêm 1 máy in tên `PrinterTool RAW - <tên>` — đây là hàng đợi trung chuyển, KHÔNG xoá, KHÔNG in trực tiếp vào nó.
2. Ghi lại IP máy chủ hiển thị trên tool. Nên đặt IP tĩnh cho máy chủ.
3. Tắt tool, khởi động lại máy chủ → service vẫn tự chạy (không cần đăng nhập vẫn phát).

## C. Máy trạm — tab "Máy trạm (1-Click)"
1. "Tìm máy chủ" (hoặc gõ IP) → "Lấy danh sách" → chọn máy in → 1-Click.
2. Tool tự gắn cổng IP, cài driver (lấy từ máy chủ nếu máy trạm chưa có), set A4, in trang thử.
3. **Tắt tool** → in từ Word, Excel, PDF, phần mềm kế toán bằng Ctrl+P → phải ra giấy.
4. Test chéo: máy chủ Win 10 ↔ máy trạm Win 11 và ngược lại.

## D. Rủi ro cần test kỹ nhất
- **Canon LBP2900 phát qua mạng** (máy in dùng giao thức CAPT): in nhiều trang, in liên tiếp 2 máy trạm cùng lúc, tắt/bật máy in giữa chừng.

Gửi lại kết quả cho Claude; Claude ghi vào PROJECT_MEMORY.md và sửa nếu có lỗi. Khi tất cả ĐẠT → build bản .exe chính thức.
