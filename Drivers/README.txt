THƯ VIỆN DRIVER OFFLINE - PrinterTool
=====================================

Thư mục này nằm CẠNH file PrinterTool.exe. Khi cắm máy in USB chưa có driver,
Tool sẽ tự quét toàn bộ thư mục này (kể cả thư mục con, nhiều cấp) để tìm
file *.inf khớp với máy in, rồi cài bằng pnputil.

CÁCH BỎ DRIVER VÀO
------------------
1. Giải nén bộ driver của hãng (zip / exe / cab) ra thư mục thường - phải
   thấy được file .inf cùng các file .cat, .dll, .sys đi kèm.
2. Copy NGUYÊN thư mục đó vào đây, mỗi máy in / mỗi hãng một thư mục:

      Drivers\
        Canon_LBP2900\
          x64\    <- driver cho Windows 64-bit (có file .inf)
          x86\    <- driver cho Windows 32-bit (có file .inf)
        Epson_L3110\
          ...

3. Với bộ driver có cả 2 kiến trúc: để thư mục x64 và x86 riêng như trên.
   Tool tự đọc kiến trúc trong file .inf (NTamd64 / NTx86 / NTarm64) và chỉ
   dùng driver hợp với Windows của máy đang chạy. Máy 32-bit cần có thư mục
   x86, máy 64-bit cần có thư mục x64.
4. KHÔNG sửa nội dung file .inf (sẽ hỏng chữ ký .cat, Windows sẽ từ chối).
5. Bấm "Quét lại" trong Tool (hoặc cắm lại USB) - không cần khởi động lại Tool.

LƯU Ý
-----
- Tool khớp theo Hardware ID của máy in (ví dụ USBPRINT\CanonLBP2900287A).
  Nếu không khớp được Hardware ID, Tool thử khớp theo tên model.
- Đây chỉ là nơi chứa driver. Muốn tải driver từ mạng, sửa file drivers.json
  (cũng nằm cạnh PrinterTool.exe): điền url tải chính hãng, sha256 và loại
  file (zip / cab / exe).
- File này (README.txt) có thể giữ nguyên, Tool bỏ qua file không phải .inf.
