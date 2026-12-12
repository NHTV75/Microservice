/* =========================================================================
 * Cấu hình địa chỉ các service + tiện ích gọi API dùng chung cho frontend.
 *  - Chạy qua API Gateway (docker compose, http://localhost:8080): mọi API cùng origin.
 *  - Chạy dev trực tiếp (FastAPI :8000, Order :5002, Payment :5003) hoặc mở file: gọi thẳng service.
 * ========================================================================= */
(function () {
    const isHttp = location.protocol.startsWith('http');
    const host = isHttp ? location.hostname : '127.0.0.1';
    const direct = !isHttp || location.port === '8000';
    window.API = direct
        ? { USER: `http://${host}:8000`, PRODUCT: `http://${host}:8001`, ORDER: `http://${host}:5002`, PAYMENT: `http://${host}:5003` }
        : { USER: '', PRODUCT: '', ORDER: '', PAYMENT: '' };
})();

function extractError(data, status) {
    if (data && typeof data === 'object') {
        if (typeof data.detail === 'string' && data.detail) return data.detail;
        if (Array.isArray(data.detail)) return data.detail.map(d => d.msg || JSON.stringify(d)).join('; ');
        if (data.errors) return Object.values(data.errors).flat().join('; ');
        if (data.title) return data.title;
    }
    if (status === 429) return 'Bạn thao tác quá nhanh, vui lòng thử lại sau ít phút';
    if (status === 503 || status === 502) return 'Dịch vụ tạm thời không khả dụng, vui lòng thử lại sau';
    return `Lỗi HTTP ${status}`;
}

let _kickingOut = false;
function kickOut(reason) {
    if (_kickingOut) return;
    _kickingOut = true;
    localStorage.clear();
    sessionStorage.clear();
    const q = reason ? `?error=${encodeURIComponent(reason)}` : '';
    location.replace('index.html' + q);
}

/** Gọi API JSON. Ném Error(message) kèm .status nếu thất bại. Tự đẩy ra đăng nhập khi 401 (khóa/hết hạn). */
async function apiFetch(url, opts = {}) {
    const headers = Object.assign({ 'Content-Type': 'application/json' }, opts.headers || {});
    const token = localStorage.getItem('ecommerce_token');
    if (token && opts.auth !== false) headers['Authorization'] = `Bearer ${token}`;

    let res;
    try {
        res = await fetch(url, {
            method: opts.method || 'GET',
            headers,
            body: opts.body !== undefined ? JSON.stringify(opts.body) : undefined
        });
    } catch (e) {
        const err = new Error('Không kết nối được máy chủ. Vui lòng kiểm tra các service đang chạy.');
        err.status = 0;
        throw err;
    }

    const text = await res.text();
    let data = null;
    if (text) { try { data = JSON.parse(text); } catch { data = text; } }

    if (!res.ok) {
        const msg = extractError(data, res.status);
        if (res.status === 401 && opts.auth !== false) {
            kickOut(msg);
        }
        const err = new Error(msg);
        err.status = res.status;
        err.data = data;
        err.requestId = res.headers.get('X-Request-ID');
        throw err;
    }
    return data;
}

const fmtVND = n => new Intl.NumberFormat('vi-VN', { style: 'currency', currency: 'VND' }).format(n || 0);
/** Server lưu giờ UTC; chuỗi không có múi giờ -> coi là UTC. */
const parseUtc = s => new Date(/[zZ]|[+-]\d\d:\d\d$/.test(s) ? s : s + 'Z');
const fmtDate = s => {
    if (!s) return '';
    const d = parseUtc(s);
    return d.toLocaleDateString('vi-VN') + ' ' + d.toLocaleTimeString('vi-VN');
};
const escapeHtml = s => String(s ?? '').replace(/[&<>"']/g, c =>
    ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const newUuid = () => (crypto.randomUUID ? crypto.randomUUID()
    : 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, c => {
        const r = Math.random() * 16 | 0;
        return (c === 'x' ? r : (r & 0x3 | 0x8)).toString(16);
    }));

const ORDER_STATUS_COLOR = {
    'Chờ thanh toán': '#e67e22', 'Chờ xác nhận': '#7f8c8d', 'Đang giao': '#3498db',
    'Hoàn thành': '#27ae60', 'Đã hủy': '#e74c3c'
};
const PAYMENT_STATE_TEXT = {
    Unpaid: 'Chưa thanh toán', AwaitingOtp: 'Chờ nhập OTP', CodPending: 'COD - thu khi giao',
    Paid: 'Đã thanh toán', Refunded: 'Đã hoàn tiền', Cancelled: 'Đã hủy giao dịch'
};
const PAYMENT_STATUS_TEXT = {
    AwaitingOtp: 'Chờ OTP', Pending: 'Chờ thu COD', Succeeded: 'Thành công',
    Failed: 'Thất bại', Cancelled: 'Đã hủy', Refunded: 'Đã hoàn tiền'
};
const LEDGER_TEXT = { Initial: 'Khởi tạo ví', TopUp: 'Nạp tiền', Debit: 'Thanh toán', Refund: 'Hoàn tiền' };

function statusBadge(status) {
    const color = ORDER_STATUS_COLOR[status] || '#333';
    return `<span style="display:inline-block;padding:3px 10px;border-radius:12px;font-size:12px;font-weight:600;color:white;background:${color}">${escapeHtml(status)}</span>`;
}

/* =========================================================================
 * Giám sát phiên đăng nhập theo thời gian thực (mỗi 2 giây + khi focus tab):
 * Khi Admin khóa/xóa tài khoản hoặc hạ quyền trong user-service, user đang online
 * sẽ lập tức bị đẩy ra trang đăng nhập kèm thông báo lý do.
 * ========================================================================= */
(function startSessionGuard() {
    const page = (location.pathname.split('/').pop() || 'index.html').toLowerCase();
    if (page === 'index.html') return;

    async function verifySession() {
        const tok = localStorage.getItem('ecommerce_token');
        if (!tok || _kickingOut) return;
        try {
            const res = await fetch(`${API.USER}/user/session`, {
                method: 'GET',
                headers: { 'Authorization': `Bearer ${tok}` },
                cache: 'no-store'
            });
            if (res.status === 401) {
                let msg = 'Phiên đăng nhập đã hết hạn hoặc tài khoản đã bị khóa!';
                try {
                    const body = await res.json();
                    if (body && body.detail) msg = body.detail;
                } catch { }
                kickOut(msg);
                return;
            }
            if (res.ok) {
                const info = await res.json();
                if (page === 'admin.html' && info.role !== 'admin') {
                    alert('Quyền quản trị của bạn đã bị thu hồi!');
                    location.replace('shop.html');
                }
            }
        } catch { /* bỏ qua lỗi mạng tạm thời */ }
    }

    verifySession();
    setInterval(verifySession, 2000);
    document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') verifySession(); });
    window.addEventListener('focus', verifySession);
})();
