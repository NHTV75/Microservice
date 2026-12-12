"""
Script demo E2E & Concurrency trực tiếp trên hệ thống Docker Compose đang chạy.
Chỉ dùng thư viện chuẩn Python 3 (không cần cài thêm gói).

Cách chạy (sau khi `docker compose up -d --build`):
    python tests/demo_concurrency.py
"""
import concurrent.futures
import json
import os
import re
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

GATEWAY = os.getenv("GATEWAY_URL", "http://localhost:8080")
MAILPIT = os.getenv("MAILPIT_URL", "http://localhost:8025")
ADMIN_EMAIL = os.getenv("SEED_ADMIN_EMAIL", "admin@shop.local")
ADMIN_PASSWORD = os.getenv("SEED_ADMIN_PASSWORD", "Admin@123")


def req(method, url, body=None, token=None, form=False, headers=None):
    hdrs = dict(headers or {})
    data = None
    if body is not None:
        if form:
            data = urllib.parse.urlencode(body).encode()
            hdrs["Content-Type"] = "application/x-www-form-urlencoded"
        else:
            data = json.dumps(body).encode()
            hdrs["Content-Type"] = "application/json"
    if token:
        hdrs["Authorization"] = f"Bearer {token}"
    r = urllib.request.Request(url, data=data, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(r, timeout=15) as resp:
            raw = resp.read().decode()
            return resp.status, (json.loads(raw) if raw else None)
    except urllib.error.HTTPError as e:
        raw = e.read().decode()
        try:
            payload = json.loads(raw)
        except Exception:
            payload = raw
        return e.code, payload


def login(email, password):
    st, data = req("POST", f"{GATEWAY}/login", {"username": email, "password": password}, form=True)
    assert st == 200, f"Login thất bại ({st}): {data}"
    return data["access_token"]


def register_user(email, password):
    st, data = req("POST", f"{GATEWAY}/register", {"email": email, "password": password, "username": email.split("@")[0]})
    assert st in (200, 201), f"Register thất bại ({st}): {data}"
    return login(email, password)


def latest_otp_from_mailpit(recipient, after_count=0):
    """Đọc mã OTP 6 số mới nhất gửi tới recipient từ Mailpit API."""
    for _ in range(20):
        st, data = req("GET", f"{MAILPIT}/api/v1/search?query=to:{urllib.parse.quote(recipient)}")
        if st == 200 and data and len(data.get("messages", [])) > after_count:
            msg_id = data["messages"][0]["ID"]
            _, msg = req("GET", f"{MAILPIT}/api/v1/message/{msg_id}")
            m = re.search(r"\b(\d{6})\b", msg.get("Text", ""))
            if m:
                return m.group(1), len(data["messages"])
        time.sleep(0.3)
    raise RuntimeError(f"Không tìm thấy email OTP cho {recipient} trên Mailpit ({MAILPIT})")


def main():
    print("=== 1. Kiểm tra Gateway & chặn API nội bộ ===")
    st, data = req("GET", f"{GATEWAY}/gateway/health")
    assert st == 200, f"Gateway không phản hồi: {st}"
    st_internal, _ = req("POST", f"{GATEWAY}/internal/payments", {})
    assert st_internal == 404, f"Gateway phải chặn /internal/* (nhận {st_internal})"
    print("OK: Gateway hoạt động, /internal/* đã bị chặn (404).")

    admin_token = login(ADMIN_EMAIL, ADMIN_PASSWORD)
    tag = uuid.uuid4().hex[:6]

    # Tạo sản phẩm test tồn kho = 3, giá = 600,000đ trên product-service
    prod_name = f"DemoLimited-{tag}"
    st, prod = req("POST", f"{GATEWAY}/products",
                   {"name": prod_name, "price": 600_000, "stock": 3, "category": "Demo", "is_active": True},
                   token=admin_token)
    assert st == 201, f"Tạo sản phẩm thất bại ({st}): {prod}"
    pid = prod["id"]
    print(f"Đã tạo sản phẩm '{prod_name}' (id={pid}, giá=600,000đ, tồn kho=3).")

    # Tạo thêm sản phẩm giá 1,200,000đ tồn kho 20 cho test ví
    prod2_name = f"DemoWallet-{tag}"
    st, prod2 = req("POST", f"{GATEWAY}/products",
                    {"name": prod2_name, "price": 1_200_000, "stock": 20, "category": "Demo", "is_active": True},
                    token=admin_token)
    assert st == 201, f"Tạo sản phẩm 2 thất bại ({st}): {prod2}"
    pid2 = prod2["id"]

    print("\n=== 2. Concurrency #1: 8 người cùng mua sản phẩm chỉ còn 3 cái (Chống oversell) ===")
    users = [register_user(f"stock_{tag}_{i}@shopdemo.com", "Pass@123") for i in range(8)]

    def buy_one(tok):
        return req("POST", f"{GATEWAY}/api/orders",
                   {"shippingAddress": "123 Lê Lợi, Q1", "items": [{"productId": pid, "quantity": 1}]},
                   token=tok)

    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as ex:
        results = list(ex.map(buy_one, users))

    created = [r for r in results if r[0] == 201]
    conflicts = [r for r in results if r[0] == 409]
    print(f"Kết quả: {len(created)} đơn tạo thành công (201), {len(conflicts)} đơn bị từ chối hết hàng (409).")
    assert len(created) == 3 and len(conflicts) == 5

    print("\n=== 3. Concurrency #2: 10 request xác nhận OTP CÙNG LÚC cho 1 đơn (Chống trừ tiền trùng) ===")
    email1 = f"doublepay_{tag}@shopdemo.com"
    tok1 = register_user(email1, "Pass@123")
    # Ví mới mặc định 0đ -> Admin nạp 2,000,000đ để chạy kịch bản test
    assert req("POST", f"{GATEWAY}/api/payments/admin/wallets/topup",
               {"userEmail": email1, "amount": 2_000_000}, token=admin_token)[0] == 200
    st, order = req("POST", f"{GATEWAY}/api/orders",
                    {"shippingAddress": "45 Nguyễn Huệ", "items": [{"productId": pid2, "quantity": 1}]},
                    token=tok1, headers={"Idempotency-Key": uuid.uuid4().hex})
    assert st == 201
    st, _ = req("POST", f"{GATEWAY}/api/orders/{order['id']}/checkout", {"method": "Wallet"}, token=tok1)
    assert st == 200
    otp, _ = latest_otp_from_mailpit(email1)

    with concurrent.futures.ThreadPoolExecutor(max_workers=10) as ex:
        res_confirms = list(ex.map(
            lambda _: req("POST", f"{GATEWAY}/api/orders/{order['id']}/checkout/confirm", {"otp": otp}, token=tok1),
            range(10)))

    _, wallet = req("GET", f"{GATEWAY}/api/payments/wallet", token=tok1)
    print(f"Sau 10 confirm đồng thời -> Số dư ví: {wallet['balance']:,}đ (kỳ vọng 800,000đ).")
    assert wallet["balance"] == 800_000, f"Sai số dư: {wallet['balance']}"

    print("\n=== 4. Concurrency #3: 3 đơn x 1,200,000đ xác nhận CÙNG LÚC trên ví 2,000,000đ (Không âm ví) ===")
    email2 = f"overdraft_{tag}@shopdemo.com"
    tok2 = register_user(email2, "Pass@123")
    assert req("POST", f"{GATEWAY}/api/payments/admin/wallets/topup",
               {"userEmail": email2, "amount": 2_000_000}, token=admin_token)[0] == 200
    pending = []
    mail_count = 0
    for _ in range(3):
        _, o = req("POST", f"{GATEWAY}/api/orders",
                   {"shippingAddress": "99 Hai Bà Trưng", "items": [{"productId": pid2, "quantity": 1}]}, token=tok2)
        st, _ = req("POST", f"{GATEWAY}/api/orders/{o['id']}/checkout", {"method": "Wallet"}, token=tok2)
        assert st == 200
        code, mail_count = latest_otp_from_mailpit(email2, after_count=mail_count)
        pending.append((o["id"], code))

    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as ex:
        res_multi = list(ex.map(
            lambda item: req("POST", f"{GATEWAY}/api/orders/{item[0]}/checkout/confirm", {"otp": item[1]}, token=tok2),
            pending))

    ok_cnt = sum(1 for st, _ in res_multi if st == 200)
    fail_cnt = sum(1 for st, _ in res_multi if st == 402)
    _, wallet2 = req("GET", f"{GATEWAY}/api/payments/wallet", token=tok2)
    print(f"Kết quả: {ok_cnt} thành công (200), {fail_cnt} từ chối không đủ tiền (402). Số dư còn: {wallet2['balance']:,}đ.")
    assert ok_cnt == 1 and fail_cnt == 2 and wallet2["balance"] == 800_000

    print("\n=== 5. Saga Compensation: Hủy đơn đã thanh toán -> hoàn tiền + hoàn kho ===")
    st, cancelled = req("POST", f"{GATEWAY}/api/orders/{order['id']}/cancel", {"reason": "Demo saga"}, token=tok1)
    assert st == 200 and cancelled["status"] == "Đã hủy" and cancelled["paymentState"] == "Refunded"
    _, wallet_after = req("GET", f"{GATEWAY}/api/payments/wallet", token=tok1)
    print(f"Đã hủy đơn #{order['id']} -> Số dư ví hoàn về: {wallet_after['balance']:,}đ (kỳ vọng 2,000,000đ).")
    assert wallet_after["balance"] == 2_000_000

    print("\n✅ TẤT CẢ KỊCH BẢN E2E & CONCURRENCY ĐỀU ĐẠT!")


if __name__ == "__main__":
    main()
