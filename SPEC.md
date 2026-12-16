# SPEC kỹ thuật (Opus) — PrinterTool

Tài liệu này là yêu cầu chi tiết Opus giao cho Sonnet. Mọi thay đổi spec phải ghi vào PROJECT_MEMORY.md mục 7.

## 0. Cấu trúc solution

```
PrinterTool.sln
src/PrinterTool.Core/      (class library, net8.0-windows, mọi logic, KHÔNG có UI)
src/PrinterTool/           (WinExe, net8.0-windows, UseWindowsForms, app.manifest requireAdministrator)
tests/PrinterTool.Tests/   (xUnit, test logic thuần không cần máy in)
Drivers/                   (thư viện driver offline, kỹ thuật viên tự bỏ vào; có README.txt)
drivers.json               (danh mục tải online, copy ra cạnh exe)
```

- Package: `System.Management`, `Microsoft.Extensions.Hosting.WindowsServices` (8.x). Không thêm thư viện khác nếu không cần.
- Publish: `dotnet publish src/PrinterTool -c Release -r win-x64 -p:PublishSingleFile=true -p:SelfContained=true -p:IncludeNativeLibrariesForSelfExtract=true`.
- Giao diện tiếng Việt có dấu. Nullable enable. Mọi thao tác dài chạy async, không treo UI.
- Log: `Logger` ghi file `%ProgramData%\PrinterTool\logs\yyyy-MM-dd.log` + đẩy lên ô log trên UI.

## 1. Lớp hạ tầng (Core)

- `ProcessRunner.RunAsync(file, args, timeout)` → (exitCode, stdout, stderr). Dùng cho pnputil, powershell, sc.exe, netsh. Đọc output dạng UTF-8/OEM đúng (pnputil in theo OEM codepage — dùng `Console.OutputEncoding`/`CodePagesEncodingProvider` codepage OEM của máy).
- `PowerShellRunner`: chạy `powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command <script>`; truyền tham số qua biến được escape bằng single-quote (`'` → `''`). Không ghép chuỗi người dùng thô.
- `Winspool` (P/Invoke, CharSet.Unicode, SetLastError=true): `OpenPrinterW`, `ClosePrinter`, `StartDocPrinterW` (DOC_INFO_1, pDatatype="RAW"), `StartPagePrinter`, `WritePrinter`, `EndPagePrinter`, `EndDocPrinter`, `DocumentPropertiesW`, `GetPrinterW`/`SetPrinterW` level 2 (hoặc 9 cho per-user) để đổi DEVMODE dmPaperSize. Bọc trong `SafeHandle`.

## 2. Module A — Cài Driver 1 chạm

### A1. Phát hiện máy in USB
- `UsbPrinterWatcher`: `ManagementEventWatcher` với
  `SELECT * FROM __InstanceCreationEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_PnPEntity'`
  rồi lọc trong code: `PNPDeviceID` bắt đầu `USBPRINT\` HOẶC (`PNPClass`='Printer'). Có nút "Quét lại" quét toàn bộ `Win32_PnPEntity` hiện có.
- Với mỗi thiết bị lấy: `PNPDeviceID`, `Name`, `HardwareID[]`, `CompatibleID[]`, `ConfigManagerErrorCode` (28 = chưa có driver), `Present`.
- Hardware ID USB máy in dạng `USBPRINT\CanonLBP2900287A`; ID cha `USB\VID_04A9&PID_2676`.

### A2. Tìm driver (đúng thứ tự, dừng ở bước thành công)
1. **Đã có**: thiết bị ConfigManagerErrorCode=0 và đã có queue `Win32_Printer` với PortName là cổng USB tương ứng → bỏ qua cài, chuyển sang A4/test.
2. **Driver Store**: chạy `pnputil /scan-devices`, đợi 10 s, kiểm tra lại.
3. **Thư viện offline**: duyệt đệ quy `<thư mục exe>\Drivers\**\*.inf`. `InfParser` đọc INF (UTF-16 hoặc ANSI, bỏ comment `;`, nối dòng `\`), lấy `[Manufacturer]` → các section model (có decoration như `NTamd64`, `NTx86`, `NTamd64.6.0`) → mỗi dòng `"Tên model" = InstallSection, HWID1, HWID2…`. Trả danh sách (InfPath, ModelName, HardwareIds, Architecture). Chỉ nhận section hợp kiến trúc máy (amd64/x86/arm64 hoặc không decoration). Khớp không phân biệt hoa/thường; ưu tiên khớp HardwareID trước, CompatibleID sau.
4. **Online**: đọc `drivers.json` (cạnh exe). Khớp bằng `hardwareIds` (hỗ trợ `*` wildcard) hoặc `models`. Tải về `%ProgramData%\PrinterTool\cache\<id>\`, kiểm `sha256` nếu có, giải nén: `.zip` (ZipFile), `.cab` (`expand.exe -F:* x dst`), `.exe` dùng `extractArgs` trong catalog (vd `/s /x` tuỳ hãng) hoặc bỏ qua nếu không có. Sau giải nén quay lại bước 3 trên thư mục cache.
- Cài: `pnputil /add-driver "<inf>" /install`. Exit code 0 = OK, 3010 = cần khởi động lại (báo rõ), 259 = không có thiết bị khớp (với máy trạm vẫn OK vì chỉ cần stage). Sau đó đợi tối đa 60 s đến khi queue xuất hiện (`Win32_Printer` có PortName dạng `USB0xx` mới hoặc DriverName = ModelName).
- Nếu cài xong mà không tự sinh queue: tự `Add-PrinterDriver -Name '<ModelName>'` + `Add-Printer -Name '<ModelName>' -DriverName '<ModelName>' -PortName '<USB0xx còn trống mới nhất>'`.

### A3. Khổ giấy
- `PaperPolicy.IsReceiptOrLabel(printerName, driverName, paperSizes)`: true nếu tên/driver chứa (không phân biệt hoa thường) một trong: `POS`, `Receipt`, `Thermal`, `Label`, `XP-`, `XPrinter`, `TSC`, `Zebra`, `Godex`, `Bixolon`, `Citizen`, `Star TSP`, `Epson TM-`, `TM-T`, `Gprinter`, `Rongta`, `Sewoo`, `80mm`, `58mm`; HOẶC danh sách PaperSizes không có A4 và khổ lớn nhất rộng < 120 mm. → GIỮ NGUYÊN.
- Ngược lại set A4: (1) `Set-PrintConfiguration -PrinterName '<n>' -PaperSize A4`; (2) nếu lỗi → fallback winspool: GetPrinter level 2 lấy DEVMODE → `DocumentProperties` với DM_PAPERSIZE=9 (DMPAPER_A4) → SetPrinter level 2. Sau đó đọc lại để xác nhận A4; báo kết quả.
- Không set nếu A4 đã là mặc định.

### A4. In trang thử
- Gọi phương thức WMI `Win32_Printer.PrintTestPage` (ReturnValue 0 = OK). Fallback: `rundll32 printui.dll,PrintUIEntry /k /n "<tên>"`.
- Sau đó kiểm `Win32_PrintJob` của máy in đó trong 30 s: hiện trạng thái (đang in / lỗi / kẹt). Báo rõ cho kỹ thuật viên.

### A5. UI tab "Cài Driver"
- Danh sách thiết bị máy in USB đang cắm (tên, Hardware ID, trạng thái driver). Checkbox "Tự động cài khi cắm USB" (mặc định bật). Nút: Quét lại / Cài driver / Set A4 / In thử / Mở thư mục Drivers. Ô log.

## 3. Module B — Máy chủ (phát máy in qua IP)

- Cấu hình `%ProgramData%\PrinterTool\server.json`: `[{ "printerName": "...", "port": 9100, "enabled": true }]`.
- Exe chạy với tham số `--service` → chế độ Windows Service (`Host.CreateDefaultBuilder().UseWindowsService()`), tên service `PrinterToolRawServer`, hiển thị "PrinterTool - Phat may in IP 9100".
- Cài service: copy exe vào `%ProgramFiles%\PrinterTool\PrinterTool.exe` (để không phụ thuộc USB/Desktop), `sc.exe create PrinterToolRawServer binPath= "\"...\PrinterTool.exe\" --service" start= auto DisplayName= "..."`, `sc.exe failure PrinterToolRawServer reset= 86400 actions= restart/5000/restart/5000/restart/5000`, `sc.exe start`. Gỡ: stop + delete. Cập nhật cấu hình → restart service.
- `RawPrintServer`: mỗi máy in một `TcpListener(IPAddress.Any, port)`. Mỗi kết nối:
  - Đọc chunk 64 KB. Chỉ `StartDocPrinter` (datatype RAW, tên job `"Mạng - <IP client> - <giờ>"`) khi nhận byte đầu tiên (kết nối không dữ liệu = không tạo job rỗng).
  - Ghi từng chunk bằng `WritePrinter` (kiểm tra số byte ghi được, lặp nếu ghi thiếu).
  - Kết thúc job khi client đóng (ReadAsync trả 0) hoặc idle quá 120 s → `EndPagePrinter` + `EndDocPrinter`. Lỗi giữa chừng → `EndDocPrinter` vẫn gọi (finally), log lỗi.
  - Nhiều client cùng lúc: cho phép, spooler tự xếp hàng.
- Firewall: `netsh advfirewall firewall add rule name="PrinterTool RAW <port>" dir=in action=allow protocol=TCP localport=<port> profile=private,domain` (xoá rule trùng tên trước khi thêm). Thêm rule cho cổng info 9180 và UDP 9181.
- **Cổng thông tin (D13)**: service mở HTTP đơn giản cổng 9180 (`HttpListener` hoặc TcpListener tự đọc request) trả `GET /printers` → JSON `[{ printerName, driverName, port, isReceipt }]` và `GET /driver/<printerName>?arch=x64` → zip gói driver xuất bằng `pnputil /export-driver <oem#.inf> <tmp>` (lấy oem#.inf từ `Win32_PrinterDriver.InfName`/driver store). Chỉ phục vụ GET, chỉ đọc.
- **Tìm máy chủ trong LAN (D14)**: service nghe UDP 9181, nhận chuỗi `PRINTERTOOL_DISCOVER` → trả `PRINTERTOOL_HERE|<hostname>|9180`.
- UI tab "Máy chủ": danh sách máy in trên máy (bỏ máy in ảo PDF/XPS/Fax/OneNote), checkbox chia sẻ + ô cổng (tự gợi ý 9100, 9101…), nút "Bật phát máy in" (lưu cấu hình, cài/khởi động service, mở firewall), "Tắt phát", trạng thái service, danh sách IP LAN của máy (IPv4, bỏ 169.254), cảnh báo nếu IP là DHCP (gợi ý đặt IP tĩnh). Nút "Test vòng lặp" gửi job thử tới 127.0.0.1:<port>.

## 4. Module C — Máy trạm 1-Click

- Ô IP máy chủ + nút "Tìm máy chủ" (UDP broadcast 9181, chờ 2 s). Nút "Lấy danh sách" gọi `http://<ip>:9180/printers`.
- Kiểm tra kết nối TCP tới `<ip>:<port>` trước khi gắn.
- 1-Click cho máy in đã chọn:
  1. Port: tên `IP_<ip>_<port>`; nếu chưa có: `Add-PrinterPort -Name ... -PrinterHostAddress '<ip>' -PortNumber <port>` (giao thức RAW, SNMP TẮT).
  2. Driver: nếu `Get-PrinterDriver -Name '<driverName>'` đã có → dùng. Không thì tìm theo thứ tự: thư viện offline (khớp ModelName = driverName) → `drivers.json` (khớp `models`) → tải từ máy chủ `/driver/...` (chỉ khi cùng kiến trúc). Stage `pnputil /add-driver <inf>` rồi `Add-PrinterDriver -Name '<driverName>'`.
  3. `Add-Printer -Name '<printerName> (máy chủ <hostname>)' -DriverName ... -PortName ...` (nếu trùng tên thì cập nhật port/driver).
  4. Set A4 theo A3 (trừ máy bill/tem), in trang thử theo A4.
- Máy trạm KHÔNG cài service, KHÔNG cần Tool chạy sau khi gắn.

## 5. Kiểm thử bắt buộc (Claude tự chạy trước khi giao)

- Unit: InfParser (INF mẫu có decoration, UTF-16, dòng nối), khớp hardware ID/wildcard, PaperPolicy, parse drivers.json, PowerShell escape.
- Tích hợp trên máy dev: tạo máy in test driver "Generic / Text Only" trỏ Local Port là file → chạy RawPrintServer cổng 9100 → máy trạm tạo port TCP 127.0.0.1:9100 + driver Generic/Text → in → so file đầu ra khớp byte. Kiểm firewall rule tạo/xoá, service cài/gỡ, set A4 trên máy in thật đã có (đọc lại xác nhận), PrintTestPage.
- Test cần người dùng làm với máy thật: cắm USB máy in chưa có driver, LBP2900 qua mạng (rủi ro R1), Win10 ↔ Win11.
