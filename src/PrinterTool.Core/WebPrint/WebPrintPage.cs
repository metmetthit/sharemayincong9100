namespace PrinterTool.Core.WebPrint;

/// <summary>Trang web duy nhất (HTML + CSS + JS nhúng, không CDN) phục vụ ở GET / — chạy trên iOS Safari, Android Chrome, máy tính.</summary>
public static class WebPrintPage
{
    public const string Html = """
<!DOCTYPE html>
<html lang="vi">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="color-scheme" content="light dark">
<meta name="robots" content="noindex, nofollow">
<title>In từ điện thoại</title>
<style>
:root{--bg:#f2f4f7;--card:#ffffff;--fg:#17202a;--muted:#5d6b78;--pri:#0b63e5;--bd:#d3dae2;--ok:#10793a;--err:#c0262d;--bar:#dfe5ec}
@media (prefers-color-scheme:dark){:root{--bg:#12161a;--card:#1c2228;--fg:#eceff3;--muted:#9aa7b3;--pri:#3d8bff;--bd:#36414c;--ok:#47c471;--err:#ff6b70;--bar:#2c353e}}
*{box-sizing:border-box}
html{-webkit-text-size-adjust:100%}
body{margin:0;background:var(--bg);color:var(--fg);font:16px/1.45 -apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,"Helvetica Neue",Arial,sans-serif}
main{max-width:540px;margin:0 auto;padding:16px 16px calc(24px + env(safe-area-inset-bottom))}
h1{font-size:24px;margin:8px 0 14px}
.card{background:var(--card);border:1px solid var(--bd);border-radius:14px;padding:16px;margin-bottom:14px}
label,.lbl{display:block;font-weight:600;margin:14px 0 6px}
.card>label:first-child,.card>.lbl:first-child{margin-top:0}
input[type=text],input[type=number],select{width:100%;font-size:18px;padding:12px;border-radius:10px;border:1px solid var(--bd);background:var(--bg);color:var(--fg);-webkit-appearance:none;appearance:none}
select{background-image:linear-gradient(45deg,transparent 50%,var(--muted) 50%),linear-gradient(135deg,var(--muted) 50%,transparent 50%);background-position:calc(100% - 20px) 50%,calc(100% - 14px) 50%;background-size:6px 6px;background-repeat:no-repeat;padding-right:36px}
input[type=file]{width:100%;font-size:16px;padding:10px;border:2px dashed var(--bd);border-radius:10px;background:var(--bg);color:var(--fg)}
.pin{letter-spacing:.45em;text-align:center;font-size:30px!important}
button{display:block;width:100%;min-height:52px;font-size:19px;font-weight:700;border:0;border-radius:12px;background:var(--pri);color:#fff;cursor:pointer;margin-top:16px}
button:disabled{opacity:.45;cursor:default}
.copies{display:flex;align-items:center;gap:10px}
.copies button{width:56px;min-height:48px;margin:0;font-size:26px;padding:0;background:var(--bar);color:var(--fg)}
.copies input{text-align:center;flex:1;min-width:0}
.file{border:1px solid var(--bd);border-radius:10px;padding:10px 12px;margin:8px 0;background:var(--bg)}
.file .n{word-break:break-all;font-weight:600}
.file .s{color:var(--muted);font-size:14px}
.bar{height:8px;background:var(--bar);border-radius:4px;overflow:hidden;margin-top:8px}
.bar>i{display:block;height:100%;width:0;background:var(--pri);transition:width .15s}
.msg{margin:8px 0 0;font-size:15px}
.ok{color:var(--ok)}.err{color:var(--err)}.muted{color:var(--muted);font-size:14px}
.hidden{display:none!important}
</style>
</head>
<body>
<main>
<h1>In từ điện thoại</h1>
<noscript><div class="card err">Trình duyệt cần bật JavaScript để dùng trang này.</div></noscript>

<section id="loginView" class="card hidden">
<label for="pin">Nhập mã PIN gồm 6 số</label>
<input id="pin" class="pin" type="text" inputmode="numeric" pattern="[0-9]*" maxlength="6" autocomplete="off" autocorrect="off" autocapitalize="off" spellcheck="false" placeholder="••••••">
<button id="btnLogin" type="button">Vào</button>
<p id="loginMsg" class="msg err" role="alert"></p>
<p class="muted">Mã PIN in trên tờ hướng dẫn hoặc hiện trong phần mềm PrinterTool của máy chủ.</p>
</section>

<section id="printView" class="hidden">
<div class="card">
<div id="printerBox">
<label for="printer">Máy in</label>
<select id="printer"></select>
</div>
<div id="printerOne" class="hidden"><div class="lbl">Máy in</div><div id="printerName"></div></div>

<label for="files">Chọn ảnh hoặc file PDF</label>
<input id="files" type="file" multiple accept="image/*,application/pdf">
<div id="fileList"></div>

<div class="lbl">Số bản in</div>
<div class="copies">
<button id="btnMinus" type="button" aria-label="Giảm">−</button>
<input id="copies" type="number" inputmode="numeric" min="1" max="20" value="1">
<button id="btnPlus" type="button" aria-label="Tăng">+</button>
</div>

<button id="btnPrint" type="button" disabled>In ngay</button>
<p id="printMsg" class="msg" role="status"></p>
<p class="muted">Mỗi file tối đa 30 MB, PDF tối đa 50 trang, tối đa 20 bản.</p>
</div>
</section>
</main>

<script>
(function () {
'use strict';
var MAX_BYTES = 30 * 1024 * 1024;
var $ = function (id) { return document.getElementById(id); };
var printers = [];
var files = [];
var busy = false;
var maxCopies = 20;

function view(name) {
  $('loginView').classList.toggle('hidden', name !== 'login');
  $('printView').classList.toggle('hidden', name !== 'print');
}

function request(method, url, body) {
  var opts = { method: method, credentials: 'same-origin', cache: 'no-store' };
  if (method === 'POST') { opts.body = body; opts.headers = { 'Content-Type': 'application/x-www-form-urlencoded' }; }
  return fetch(url, opts).then(function (r) {
    return r.text().then(function (t) {
      var j;
      try { j = JSON.parse(t); } catch (e) { j = { ok: false, message: 'Phản hồi không hợp lệ từ máy chủ.' }; }
      return { status: r.status, json: j };
    });
  });
}

function loadStatus() {
  return request('GET', '/status').then(function (r) {
    if (r.status === 200 && r.json.ok) { setup(r.json); view('print'); }
    else { view('login'); }
  }).catch(function () {
    view('login');
    $('loginMsg').textContent = 'Không kết nối được máy chủ. Kiểm tra Wi-Fi.';
  });
}

function setup(s) {
  printers = s.printers || [];
  maxCopies = s.maxCopies || 20;
  $('copies').max = String(maxCopies);
  var sel = $('printer');
  while (sel.firstChild) sel.removeChild(sel.firstChild);
  printers.forEach(function (p) {
    var o = document.createElement('option');
    o.value = p; o.textContent = p; sel.appendChild(o);
  });
  $('printerBox').classList.toggle('hidden', printers.length <= 1);
  $('printerOne').classList.toggle('hidden', printers.length !== 1);
  if (printers.length === 1) $('printerName').textContent = printers[0];
  if (printers.length === 0) {
    $('printMsg').className = 'msg err';
    $('printMsg').textContent = 'Máy chủ chưa chia sẻ máy in nào.';
  }
  refreshButton();
}

function login() {
  var pin = $('pin').value.replace(/[^0-9]/g, '');
  var msg = $('loginMsg');
  msg.textContent = '';
  if (pin.length !== 6) { msg.textContent = 'Hãy nhập đủ 6 số.'; return; }
  $('btnLogin').disabled = true;
  request('POST', '/login', 'pin=' + encodeURIComponent(pin)).then(function (r) {
    $('btnLogin').disabled = false;
    if (r.status === 200 && r.json.ok) { $('pin').value = ''; loadStatus(); }
    else { msg.textContent = r.json.message || 'Không đăng nhập được.'; $('pin').select(); }
  }).catch(function () {
    $('btnLogin').disabled = false;
    msg.textContent = 'Không kết nối được máy chủ. Kiểm tra Wi-Fi.';
  });
}

function fmtSize(n) {
  if (n >= 1048576) return (n / 1048576).toFixed(1) + ' MB';
  return Math.max(1, Math.round(n / 1024)) + ' KB';
}

function refreshButton() {
  $('btnPrint').disabled = busy || files.length === 0 || printers.length === 0;
}

function renderFiles() {
  var box = $('fileList');
  while (box.firstChild) box.removeChild(box.firstChild);
  files.forEach(function (f) {
    var d = document.createElement('div'); d.className = 'file';
    var n = document.createElement('div'); n.className = 'n'; n.textContent = f.file.name || 'tai-lieu';
    var s = document.createElement('div'); s.className = 's'; s.textContent = fmtSize(f.file.size);
    var bar = document.createElement('div'); bar.className = 'bar';
    var fill = document.createElement('i'); bar.appendChild(fill);
    var m = document.createElement('div'); m.className = 'msg';
    d.appendChild(n); d.appendChild(s); d.appendChild(bar); d.appendChild(m);
    box.appendChild(d);
    f.fill = fill; f.msg = m;
  });
}

function setMsg(f, text, cls) { f.msg.textContent = text; f.msg.className = 'msg ' + (cls || ''); }

function copiesValue() {
  var v = parseInt($('copies').value, 10);
  if (isNaN(v) || v < 1) v = 1;
  if (v > maxCopies) v = maxCopies;
  return v;
}

function uploadOne(f, printer, copies, next) {
  if (f.file.size > MAX_BYTES) { setMsg(f, 'File quá lớn (tối đa 30 MB).', 'err'); next(true); return; }
  if (f.file.size === 0) { setMsg(f, 'File rỗng.', 'err'); next(true); return; }
  var x = new XMLHttpRequest();
  x.open('POST', '/upload?printer=' + encodeURIComponent(printer) + '&copies=' + copies);
  x.setRequestHeader('X-File-Name', encodeURIComponent(f.file.name || 'tai-lieu'));
  x.timeout = 10 * 60 * 1000;
  setMsg(f, 'Đang tải lên...', '');
  x.upload.onprogress = function (e) {
    if (e.lengthComputable) f.fill.style.width = Math.round(e.loaded * 100 / e.total) + '%';
  };
  x.upload.onload = function () { f.fill.style.width = '100%'; setMsg(f, 'Đang in...', ''); };
  x.onload = function () {
    f.fill.style.width = '100%';
    var j;
    try { j = JSON.parse(x.responseText); } catch (e) { j = {}; }
    if (x.status === 200 && j.ok) { setMsg(f, j.message || 'Đã gửi máy in.', 'ok'); next(true); }
    else if (x.status === 401) { setMsg(f, 'Phiên đã hết hạn.', 'err'); next(false, true); }
    else { setMsg(f, j.message || ('Lỗi ' + x.status), 'err'); next(true); }
  };
  x.onerror = function () { setMsg(f, 'Mất kết nối tới máy chủ. Kiểm tra Wi-Fi rồi thử lại.', 'err'); next(true); };
  x.ontimeout = function () { setMsg(f, 'Quá lâu không có phản hồi. Kiểm tra máy in.', 'err'); next(true); };
  x.send(f.file);
}

function printAll() {
  if (busy || files.length === 0) return;
  var printer = printers.length === 1 ? printers[0] : $('printer').value;
  if (!printer) return;
  var copies = copiesValue();
  $('copies').value = String(copies);
  busy = true; refreshButton();
  $('printMsg').textContent = '';
  var i = 0;
  files.forEach(function (f) { f.fill.style.width = '0%'; setMsg(f, 'Đang chờ...', ''); });
  (function step() {
    if (i >= files.length) {
      busy = false;
      $('files').value = '';
      $('printMsg').className = 'msg';
      $('printMsg').textContent = 'Xong. Chọn file khác để in tiếp.';
      $('btnPrint').disabled = true;
      return;
    }
    var f = files[i++];
    uploadOne(f, printer, copies, function (ok, relogin) {
      if (relogin) {
        busy = false; files = []; refreshButton(); view('login');
        $('loginMsg').textContent = 'Phiên đã hết hạn, hãy nhập lại mã PIN.';
        return;
      }
      step();
    });
  })();
}

$('btnLogin').addEventListener('click', login);
$('pin').addEventListener('keydown', function (e) { if (e.key === 'Enter') login(); });
$('files').addEventListener('change', function () {
  files = [];
  var list = $('files').files;
  for (var k = 0; k < list.length; k++) files.push({ file: list[k] });
  $('printMsg').textContent = '';
  renderFiles(); refreshButton();
});
$('btnMinus').addEventListener('click', function () { $('copies').value = String(Math.max(1, copiesValue() - 1)); });
$('btnPlus').addEventListener('click', function () { $('copies').value = String(Math.min(maxCopies, copiesValue() + 1)); });
$('btnPrint').addEventListener('click', printAll);

loadStatus();
})();
</script>
</body>
</html>
""";
}
