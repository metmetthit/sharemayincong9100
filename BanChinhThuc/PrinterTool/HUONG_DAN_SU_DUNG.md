# PrinterTool v1.5.0 — Hướng dẫn sử dụng cho kỹ thuật viên

> **Mới ở bản 1.5.0:** giao diện đổi sang **menu bên trái** (các "tab" trong hướng dẫn này nay là mục trong menu), có ô **Tìm nhanh chức năng** (gõ không dấu được, Enter để mở). Thêm nhóm **MÁY TÍNH**: **Cấu hình máy**, **Driver máy tính**, **Dọn dẹp** (xem mục 10–12).
>
> **Mới ở bản 1.4.0: app có mật khẩu.** Mở app (hoặc chạy lệnh `--cli`) phải nhập mật khẩu của chủ tool. Nhập đúng thì **máy đó nhớ 8 giờ**. Sai 5 lần → chờ 1 phút. Nút **Khoá app** (thanh dưới cùng) khoá lại ngay — nên bấm trước khi rời máy khách. Phần đã cài (máy in phát qua mạng, máy trạm, in qua QR, AirPrint/Mopria) **vẫn chạy bình thường, không cần mật khẩu**. Quên / đổi mật khẩu: đặt mật khẩu mới rồi build lại exe (xem mục 9).
>
> **Mới ở bản 1.3.1:** in từ điện thoại (AirPrint/Mopria và quét QR) **nhanh hơn 3–5 lần** ở khâu máy chủ xử lý (PDF 1 trang ~1 giây thay vì ~3 giây). Máy in đen trắng được gửi ảnh xám nên dữ liệu gửi máy in nhỏ hơn ~4 lần. Chất lượng in giữ nguyên.
>
> **Cập nhật từ bản cũ:** chép đè `PrinterTool.exe` mới → mở tool → tab **Máy chủ (phát IP)** → bấm **Bật phát máy in** (để service chạy nền lên bản mới). Không bấm thì service vẫn chạy bản cũ (in chậm). Cấu hình, PIN, máy in đã phát giữ nguyên.

Chép **cả thư mục** (`PrinterTool.exe`, `drivers.json`, thư mục `Drivers`) sang máy cần làm. Chạy `PrinterTool.exe` → bấm **Yes** khi Windows xin quyền Admin.
Nếu Windows hiện "Windows protected your PC": bấm **More info** → **Run anyway** (file chưa ký số).
Windows 10/11 **64-bit** → chạy `PrinterTool.exe`. Windows **32-bit** → chạy `PrinterTool-32bit.exe`.

## 1. Cài driver 1 chạm — tab "Cài Driver"
1. (Tuỳ chọn) bỏ bộ driver đã giải nén (thư mục có file `.inf`) vào `Drivers\<Hãng>\<Model>\`.
2. Để tick **Tự động cài khi cắm USB** → cắm USB máy in → tool tự cài driver, đặt khổ **A4** (máy in bill/tem giữ nguyên khổ), in trang thử.
3. Máy in có cổng **LAN/WiFi**: bấm **Máy in mạng (LAN/WiFi)…** → **Quét mạng** (hoặc nhập IP) → chọn máy in, chọn driver → **Cài máy in này**.
4. Tool tự tìm driver theo thứ tự: driver có sẵn → thư mục `Drivers` → Windows Update → Microsoft Update Catalog (chạy được cả khi máy khách chặn Windows Update) → máy chủ.
5. Máy in đã cắm sẵn: bấm **Quét lại** → chọn → **Cài driver** / **Set A4** / **In thử**.

## 2. Máy chủ (máy cắm máy in USB) — tab "Máy chủ (phát IP)"
Trước tiên làm tab **Mạng** (mục 4) và tab **Nguồn điện** (mục 5).
1. Tick máy in cần phát, để cổng gợi ý (9100, 9101…), cột **Chế độ** = **Tự động** → **Bật phát máy in**.
2. Tắt tool được — phần phát chạy ngầm (Windows Service), tự chạy khi khởi động máy, kể cả chưa đăng nhập.
3. Tool tạo thêm máy in tên `PrinterTool RAW - <tên>`: hàng đợi trung chuyển, **không xoá, không in trực tiếp**.
4. Ngừng phát: **Tắt phát**.

## 2b. In từ điện thoại (quét QR) — từ bản 1.2.0

Dùng khi bạn hoặc khách muốn in **ảnh / PDF từ điện thoại hay laptop** mà **không cài app, không cài driver**. Chỉ cần cùng Wi-Fi/mạng LAN với máy chủ phát máy in.

**Bật (làm 1 lần trên máy chủ)**
1. Mở PrinterTool, vào tab **Máy chủ (phát IP)**.
2. Tick chia sẻ máy in cần dùng và bấm **Bật phát máy in** (nếu chưa).
3. Sang tab **In từ điện thoại**, mục *1. In qua mã QR*, gạt công tắc **Bật in qua mã QR**.
4. Màn hình hiện **mã QR**, **địa chỉ** (dạng `http://192.168.x.x:9190/`) và **mã PIN 6 số**. Bấm **Xem mã QR** để phóng to mã cho khách quét ngay trên màn hình.
5. Bấm **In phiếu QR** để in 1 tờ giấy có QR + PIN + 3 bước, dán cạnh máy in cho mọi người cùng quét.

Tắt: gạt công tắc sang TẮT. Cổng 9190 đóng ngay (vài giây), không cần cài lại.

**Cách in (cho người dùng điện thoại/laptop)**
1. Kết nối **cùng Wi-Fi** với máy in.
2. Mở camera, **quét mã QR** (hoặc gõ địa chỉ vào trình duyệt).
3. Nhập **PIN 6 số**.
4. Chọn máy in (nếu chỉ có 1 máy thì tự chọn), chọn **ảnh hoặc PDF** (chọn được nhiều file), chọn số bản (1–20).
5. Bấm **In ngay**. Mỗi file hiện kết quả, ví dụ "Đã gửi máy in: 3 trang".

**Giới hạn**
- Định dạng: **JPG, PNG, BMP, GIF, PDF** (tối đa **30 MB**/file, PDF tối đa **50 trang**).
- **Ảnh HEIC của iPhone không in được.** Trên iPhone vào **Cài đặt > Camera > Định dạng > Tương thích nhất**, hoặc chụp màn hình rồi in. Chọn ảnh trong app Ảnh thường được tự đổi sang JPG.
- PDF có mật khẩu không in được. Word/Excel: xuất ra PDF trước.
- In ra **giấy mặc định** của máy in; ảnh tự xoay ngang/dọc, vừa khít trang, canh giữa.
- Tối đa 3 file tải lên cùng lúc; các lệnh in xếp hàng và in lần lượt.

**Bảo mật**
- Chỉ máy trong **mạng nội bộ** (192.168.x.x, 10.x.x.x, 172.16-31.x.x) mới vào được; từ Internet bị từ chối.
- Nhập **sai PIN 5 lần**, thiết bị đó bị **khoá 10 phút**.
- Đổi PIN bất cứ lúc nào bằng nút **Đổi PIN** (mọi điện thoại đang đăng nhập bị đăng xuất; phiếu QR cũ cần in lại).
- Đăng nhập giữ **12 giờ** trên trình duyệt.

**Dòng lệnh (cho kỹ thuật viên)**
- `PrinterTool.exe --cli webprint-on` — bật, in ra PIN và địa chỉ.
- `PrinterTool.exe --cli webprint-off` — tắt.
- `PrinterTool.exe --cli webprint-pin` — tạo PIN mới.
- `PrinterTool.exe --cli webprint-status [--show-pin]` — xem trạng thái (PIN mặc định bị ẩn).

**Khi không in được**
| Hiện tượng | Cách xử lý |
|---|---|
| Quét QR không mở được trang | Điện thoại phải cùng Wi-Fi; tắt "Cách ly AP/Client isolation" trên router; kiểm tra tab In từ điện thoại báo "ĐANG BẬT". |
| Bật rồi nhưng báo chưa mở cổng 9190 | Service là bản cũ: bấm **Bật phát máy in** để cập nhật service. |
| "Chưa có máy in nào" trên trang | Tick chia sẻ máy in ở tab Máy chủ rồi bấm **Bật phát máy in**. |
| Bị khoá | Đợi 10 phút hoặc bấm **Đổi PIN**. |
| In lỗi / không ra giấy | Kiểm tra máy in còn giấy/mực, không lỗi; xem file log và báo cáo (nút xuất báo cáo có dòng "In qua QR", không chứa PIN). |
| In chậm | Xem mục **8. In chậm** ở cuối phần 2c (dùng chung cho QR và AirPrint). |

Gỡ cài đặt sẽ xoá luôn luật tường lửa "PrinterTool WEBPRINT 9190", `webprint.json` và thư mục tạm.

## 2c. In bằng nút "In" có sẵn của điện thoại (AirPrint / Mopria) — từ bản 1.3.0

**1. Tính năng này làm gì**

Máy tính chạy PrinterTool (máy chủ) sẽ "giả làm" một máy in mạng chuẩn IPP. Điện thoại cùng Wi-Fi/LAN tự thấy máy in trong hộp thoại **In** có sẵn của iPhone / Android, không cần cài app.

- Mỗi máy in đang được chia sẻ trong tab **Máy chủ** hiện thành một máy in tên **"<Tên máy in> (PrinterTool)"**.
- Hỗ trợ in: PDF, ảnh JPEG, và định dạng AirPrint (URF) / PWG Raster. Hỗ trợ số bản, in đen trắng, in 2 mặt (nếu máy in hỗ trợ).
- Tính năng **mặc định TẮT**.

**Lưu ý bảo mật:** nút In của điện thoại không hỗ trợ mã PIN. **Không có PIN: ai cùng mạng cũng in được.** Chỉ nhận kết nối từ mạng nội bộ (192.168.x.x, 10.x.x.x, 172.16-31.x.x). Chỉ bật ở mạng tin cậy.

**2. Bật / tắt**

**Cách 1 — trên giao diện:** mở tab **In từ điện thoại** → mục *2. In bằng nút In của điện thoại (AirPrint / Mopria)* → gạt công tắc → xác nhận. (Tab này dùng các máy in đang chia sẻ ở tab **Máy chủ (phát IP)**; chưa chia sẻ máy in nào thì tab sẽ nhắc.) Dòng trạng thái sẽ báo "Đang quảng bá N máy in trên mạng".

**Cách 2 — dòng lệnh (chạy bằng quyền Admin):**

```
PrinterTool.exe --cli airprint-on
PrinterTool.exe --cli airprint-off
PrinterTool.exe --cli airprint-status
PrinterTool.exe --cli airprint-list     (liệt kê máy in mDNS đang thấy trên mạng, để chẩn đoán)
```

Khi bật, tool tự mở firewall **"PrinterTool IPP 631"** (TCP) và **"PrinterTool MDNS 5353"** (UDP) cho mạng Private/Domain. Khi tắt hoặc gỡ cài đặt, hai rule này được xoá.

Điều kiện: service PrinterTool đang chạy; có ít nhất 1 máy in đang phát; mạng Windows ở chế độ **Private** (không phải Public).

**3. In từ iPhone / iPad**

1. Điện thoại nối **cùng Wi-Fi/LAN** với máy chủ.
2. Mở tài liệu / ảnh → **Chia sẻ → In** (hoặc nút In trong ứng dụng).
3. Chạm **Chọn máy in** → chọn **"<Tên> (PrinterTool)"**.
4. Chọn số bản, trang, đen trắng / 2 mặt → **In**.

**4. In từ Android**

Android 8 trở lên có sẵn **Dịch vụ in mặc định** (Default Print Service, tương thích Mopria).

1. **Cài đặt → Kết nối (hoặc Thiết bị đã kết nối) → Cài đặt kết nối khác → In → Dịch vụ in mặc định** → bật. (Tên mục khác nhau tuỳ hãng máy.)
2. Nối cùng Wi-Fi/LAN với máy chủ.
3. Mở tài liệu / ảnh → menu **⋮ → In** → chọn máy in **"<Tên> (PrinterTool)"** → **In**.

Nếu không thấy máy in: vào **Dịch vụ in mặc định → ⋮ → Thêm máy in** → nhập địa chỉ IP của máy chủ (xem mục 6).

**5. Khắc phục sự cố**

| Triệu chứng | Cách xử lý |
|---|---|
| Điện thoại không thấy máy in | (1) Kiểm tra cùng Wi-Fi/LAN. (2) Chạy `airprint-status`: phải thấy cổng 631 đang lắng nghe và đang quảng bá. (3) Mạng máy chủ phải là **Private**. (4) Thử tắt rồi bật lại tính năng. |
| **Router bật "AP isolation / Client isolation / cách ly thiết bị"** | Wi-Fi cách ly các thiết bị với nhau nên điện thoại không thấy máy chủ. Tắt tuỳ chọn này trong router, hoặc dùng cáp LAN cho máy chủ cùng lớp mạng. Một số router còn chặn multicast mDNS giữa Wi-Fi và LAN. |
| Điện thoại ở mạng khách (Guest) hoặc khác dải IP | Không thấy được — mDNS không đi qua router. Đưa cùng một mạng. |
| Cổng 631 đã bị chiếm | Dịch vụ in của Windows hoặc phần mềm khác đang dùng 631. `airprint-status` sẽ báo lỗi cổng. Dừng chương trình đó rồi bật lại. |
| Cổng UDP 5353 bị chiếm | Tool tự quảng bá mDNS trên cổng 5353 (dùng chung được với phần lớn phần mềm khác). Nếu chương trình khác giữ riêng cổng này, `airprint-status` báo lỗi quảng bá nhưng in IPP vẫn chạy: dùng cách "Thêm bằng IP" bên dưới. |
| Bật rồi nhưng không in ra | Xem tab **Máy chủ (phát IP)** (hàng đợi) và file log của tool; kiểm tra máy in vật lý có giấy / không báo lỗi. |
| Tài liệu bị từ chối "lỗi định dạng" | File hỏng hoặc dạng chưa hỗ trợ (chỉ nhận PDF, JPEG, URF, PWG Raster). Thử xuất ra PDF. |
| In chậm | Xem mục **8. In chậm** bên dưới. |
| Bản in bị co lại / lệch lề | Ảnh raster (AirPrint) được vừa khít vùng in; PDF in theo cỡ giấy chọn. Chọn đúng khổ giấy (A4, Letter…). |

Báo lỗi cho kỹ thuật: dùng chức năng tạo báo cáo trong tool — báo cáo có dòng *"AirPrint / Mopria"* ghi trạng thái, cổng 631 và kết quả quảng bá mDNS.

**6. Thêm máy in thủ công bằng địa chỉ IP**

Địa chỉ in: `ipp://<IP-máy-chủ>:631/ipp/print/<tên-ngắn>` — tên ngắn là phiên bản không dấu, chữ thường của tên máy in (ví dụ `hp-laserjet-m15w`). Xem đúng địa chỉ bằng `airprint-status` hoặc mở `http://<IP-máy-chủ>:631/` trên trình duyệt (trang trạng thái tiếng Việt).

**Windows (máy trạm):** Cài đặt → Bluetooth và thiết bị → Máy in & máy quét → Thêm thiết bị → *Máy in mà tôi muốn không có trong danh sách* → **Chọn máy in được chia sẻ theo tên** → nhập `http://<IP-máy-chủ>:631/ipp/print/<tên-ngắn>` → chọn driver gốc của máy in (hoặc "Microsoft IPP Class Driver").

**Android:** Dịch vụ in mặc định → ⋮ → **Thêm máy in** → nhập `<IP-máy-chủ>` (hoặc URI đầy đủ nếu được hỏi) → **Thêm**.

**iPhone:** thường không cần thêm tay; nếu cần dùng ứng dụng bên thứ ba hỗ trợ nhập địa chỉ IPP.

**7. Giới hạn đã biết**

- Chưa có xác thực (không PIN). Chỉ dùng trong mạng tin cậy.
- Một số điện thoại / ứng dụng hiển thị máy in sau vài giây đến vài chục giây.
- Không hỗ trợ nén gzip, không gộp nhiều tài liệu trong một lệnh in.
- Hướng giấy ngang/dọc, số trang/tờ… có thể không được áp dụng đầy đủ ở mọi ứng dụng.

**8. In chậm (áp dụng cho cả In qua QR và AirPrint/Mopria) — từ bản 1.3.1**

Thời gian bình thường ở máy chủ (bản 1.3.1): PDF 1 trang ~1 giây, 2 trang ~1,5 giây, ảnh chụp điện thoại ~1–2 giây. Sau đó tuỳ tốc độ máy in.

| Hiện tượng | Nguyên nhân / cách xử lý |
|---|---|
| Vẫn chậm như bản cũ | Service chưa cập nhật: mở tool bản mới → tab **Máy chủ (phát IP)** → **Bật phát máy in**. |
| Tờ đầu tiên chậm hơn vài giây, các lần sau nhanh | Bình thường: máy in vừa thức dậy từ chế độ ngủ, phải sấy nóng. |
| File PDF nhiều trang / ảnh rất lớn chậm | Bình thường: mỗi trang được dựng thành ảnh 300 dpi. Nên in PDF thay vì ảnh chụp trang tài liệu. |
| Muốn biết chậm ở khâu nào | Mở file log của tool: mỗi lệnh in có 1 dòng ghi thời gian từng khâu (nhận file, dựng trang, gửi máy in, tổng thời gian, dung lượng lệnh in). Gửi dòng đó (hoặc **Xuất báo cáo lỗi**) cho người hỗ trợ. |

Đo tốc độ in tại chỗ (cho kỹ thuật viên, chạy bằng quyền Admin):

```
PrinterTool.exe --cli bench-print <file.pdf|ảnh> "<Tên máy in>" [--mono] [--copies N] [--repeat N]
PrinterTool.exe --cli bench-print <file> "Microsoft Print to PDF" --to-file D:\thu.pdf     (thử không tốn giấy)
```

Lệnh này in thật ra máy in được chọn (máy in ảo PDF/XPS bắt buộc có `--to-file`) và in ra thời gian từng khâu của mỗi lần chạy.

## 3. Máy trạm — tab "Máy trạm (1-Click)"
1. **Tìm máy chủ** (hoặc gõ IP máy chủ) → **Lấy danh sách** → chọn máy in → **1-Click**.
2. Tool tự: tạo cổng IP, cài driver (lấy từ máy chủ nếu máy trạm chưa có), đặt A4, in trang thử.
3. Xong **tắt tool** → in bình thường bằng Ctrl+P từ Word, Excel, PDF, phần mềm kế toán.
4. Tick **Kết nối bằng tên máy chủ** để máy trạm không phụ thuộc IP máy chủ (tool kiểm tra tên trỏ đúng máy chủ mới dùng). Không tick thì khi đổi IP máy chủ → bấm 1-Click lại trên mỗi máy trạm.

## 4. Mạng máy chủ — tab "Mạng"
- Công tắc **Loại mạng Private** phải **BẬT** (xanh). Mạng Public thì máy trạm không kết nối được.
- Khung **IP máy chủ**: nếu đang DHCP → bấm **Đặt IP tĩnh** (giữ IP hiện tại là được, hoặc **Gợi ý IP trống**). Tool tự khôi phục nếu mất mạng.

## 5. Nguồn điện máy chủ — tab "Nguồn điện"
Bấm **Bật tất cả (khuyên dùng cho máy chủ)** → máy chủ không ngủ, không ngủ đông, giữ điện cổng USB, không tắt card mạng (chỉ khi cắm điện; màn hình vẫn tắt bình thường). Gạt từng công tắc để bật/tắt riêng; gạt tắt = trả về như cũ.

## 6. Khi gặp lỗi
- Tab **Sửa lỗi in**: xem trạng thái máy in (Offline, hết giấy, kẹt giấy…), lệnh in đang chờ và máy nào gửi; **Xoá lệnh**, **Bỏ Offline / Tiếp tục in**, **Khởi động lại dịch vụ in**, **Xoá lệnh kẹt + dọn spool** (mất mọi lệnh đang chờ trên máy này).
- Máy in không ra giấy qua mạng: ở máy chủ đổi cột **Chế độ** sang lựa chọn còn lại (Trung chuyển ↔ Hàng đợi gốc) → Bật phát lại → in thử.
- Bấm **Xuất báo cáo lỗi** (thanh dưới cùng) → gửi file `PrinterTool_BaoCao_....zip` trên Desktop cho người hỗ trợ. File không chứa tài liệu in hay mật khẩu.

## 7. Gỡ cài đặt
- Máy con cài xong xoá thư mục app thoải mái, vẫn in bình thường.
- Máy chủ: được xoá thư mục app đã chép vào, nhưng KHÔNG xoá `C:\Program Files\PrinterTool`, `C:\ProgramData\PrinterTool`, hàng đợi `PrinterTool RAW - …`.
- Gỡ hẳn: bấm **Gỡ cài đặt…** (thanh dưới) → chọn mục → **Gỡ**. Không đụng driver, máy in gốc, IP tĩnh, loại mạng.

## 8. Cổng mạng tool dùng
TCP 9100+ (in RAW), TCP 9180 (thông tin + gửi driver), UDP 9181 (tìm máy chủ), UDP 161 (trả lời SNMP để in nhanh), TCP 9190 (In qua QR — chỉ mở khi bật), TCP 631 + UDP 5353 (AirPrint/Mopria — chỉ mở khi bật). Tool tự mở tường lửa (mạng Private/Domain).

## 9. Mật khẩu app (từ bản 1.4.0)
- Mật khẩu gắn sẵn trong `PrinterTool.exe` và `PrinterTool-32bit.exe`: chép sang máy nào cũng phải nhập đúng mật khẩu mới dùng được.
- Màn hình **PrinterTool — Nhập mật khẩu** hiện khi mở app → gõ mật khẩu → **Mở khoá**. Bấm **Thoát** = đóng app.
- Nhập đúng: trong **8 giờ** mở lại trên cùng máy không phải nhập. Bấm **Khoá app** để khoá ngay (app đóng lại).
- Sai **5 lần** → khoá **1 phút** (tắt mở lại app vẫn phải chờ).
- Dòng lệnh: chạy `PrinterTool.exe --cli <lệnh>` trong cửa sổ PowerShell sẽ hỏi mật khẩu (gõ ẩn, hiện `*`). Chạy bằng script không nhập được → báo "PrinterTool đang khoá", mã thoát 5. `--cli app-lock` = khoá ngay.
- Service phát máy in **không** bị khoá: máy chủ khởi động lại vẫn phát máy in bình thường.
- **Đổi / quên mật khẩu** (làm trên máy có mã nguồn): trong thư mục dự án chạy `dotnet run --project src\PrinterTool -- --cli make-password-hash`, nhập mật khẩu mới 2 lần, rồi build lại exe. Exe cũ vẫn dùng mật khẩu cũ.
- Lưu ý: khoá này chặn người dùng thông thường; người rành phần mềm vẫn có thể bẻ khoá file exe.

## 10. Cấu hình máy — menu "MÁY TÍNH → Cấu hình máy" (từ bản 1.5.0)
- Đồng hồ chạy trực tiếp: **CPU** (% + xung hiện tại), **RAM**, **GPU**, **Mạng** (tốc độ đang dùng), **Ổ cứng** (% bận). Đồng hồ chỉ chạy khi đang mở trang này.
- Thông tin: máy (tên, loại Desktop/Laptop, hãng, model, serial), bo mạch chủ, BIOS/UEFI (UEFI/Legacy, Secure Boot), CPU, RAM từng thanh, card đồ hoạ (VRAM), ổ cứng (SSD/HDD/NVMe, phân vùng, còn trống), mạng (MAC, IP, gateway, DNS), Windows (phiên bản, ngày cài, thời gian chạy, **trạng thái kích hoạt — chỉ xem**), màn hình.
- Nút: **Quét lại**, **Sao chép** (dán vào Zalo/tin nhắn), **Xuất Excel**, **Xuất PDF** (cần máy in ảo "Microsoft Print to PDF" có sẵn trong Windows).
- Dòng lệnh: `PrinterTool.exe --cli sysinfo` (chữ), `--json`, hoặc `--xlsx D:\cauhinh.xlsx`.

## 11. Driver máy tính — menu "MÁY TÍNH → Driver máy tính" (từ bản 1.5.0)
- Mở trang là tự **quét thiết bị lỗi driver** (dấu chấm than trong Device Manager), kèm ý nghĩa mã lỗi bằng tiếng Việt. Tick **Hiện tất cả thiết bị** để xem mọi thiết bị và hãng/phiên bản/ngày driver.
- **Tìm & cài driver**: chọn thiết bị (không chọn = mọi thiết bị lỗi sửa được bằng driver) → tool tìm theo thứ tự: thư mục `Drivers` cạnh exe → driver có sẵn trong máy → Windows Update → Microsoft Update Catalog (chỉ nguồn của Microsoft) → hiện bảng driver tìm được → **bấm đồng ý mới cài**.
- **Sao lưu driver**: xuất mọi driver đang dùng ra thư mục (mặc định `D:\DriverBackup_<MÁY>_<ngày>`). Làm trước khi cài lại Windows. Có thể mất vài phút (máy thử: 87 driver, 4 GB).
- **Khôi phục driver**: chọn thư mục đã sao lưu → đồng ý → cài lại toàn bộ. Có thể cần khởi động lại máy.
- Tool KHÔNG gỡ driver, KHÔNG tắt thiết bị.
- Dòng lệnh: `--cli pc-drivers [--all]`, `--cli pc-drivers-backup [thư mục]`, `--cli pc-drivers-restore <thư mục> [--yes]`.

## 12. Dọn dẹp — menu "MÁY TÍNH → Dọn dẹp" (từ bản 1.5.0)
- Mở trang là tự **quét** (khoảng 1 giây), hiện từng mục: số file, dung lượng. Tick mục muốn dọn → **Dọn dẹp** → xác nhận.
- Các mục: file tạm của mọi tài khoản (chỉ file cũ hơn 24 giờ), file tạm Windows, cache Windows Update, báo cáo lỗi Windows, cache hình thu nhỏ, Delivery Optimization, **cache** trình duyệt (Chrome, Edge, Cốc Cốc, Brave, Firefox).
- Mặc định **không tick** (vì có thể cần giữ): **Thùng rác**, **file dump màn hình xanh** (cần khi tìm nguyên nhân lỗi), **log cũ của Windows**.
- An toàn: KHÔNG đụng Downloads, Documents, Desktop, Windows.old, dữ liệu cá nhân; KHÔNG xoá cookie, mật khẩu, lịch sử, dấu trang của trình duyệt. File đang mở tự bỏ qua. Trình duyệt đang mở sẽ được bỏ qua — đóng trình duyệt rồi quét lại.
- Dọn cache Windows Update: tool tạm dừng dịch vụ Windows Update rồi bật lại như cũ.
- Dòng lệnh: `--cli cleanup-scan`, `--cli cleanup-run <mục…|default> [--yes]`.
