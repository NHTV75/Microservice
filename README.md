# ShopMicro — E-Commerce Microservices (2 Python FastAPI + 2 C# ASP.NET Core)

Hệ thống thương mại điện tử gồm **4 microservice độc lập** sau một **API Gateway**:
1. **`user-service`** (Python / FastAPI, `:8000`): Đăng ký/đăng nhập JWT, OTP, Google SSO, hồ sơ, địa chỉ, quản lý tài khoản Admin.
2. **`product-service`** (Python / FastAPI, `:8001`): Quản lý sản phẩm (`category`, `sizes`, `image_url`, Soft Delete), giữ & hoàn tồn kho nguyên tử cho Saga.
3. **`order-service`** (C# / ASP.NET Core .NET 10, `:5002`): Saga Orchestrator đặt hàng, máy trạng thái, idempotency, bù trừ hoàn kho/hoàn tiền tự động, thống kê doanh thu.
4. **`payment-service`** (C# / ASP.NET Core .NET 10, `:5003`): Ví điện tử, sổ cái giao dịch, xác thực thanh toán bằng OTP qua email, xử lý concurrency/transaction.
- **`gateway`** (Nginx, `:8080`): API Gateway định tuyến 4 service, rate-limit, chặn `/internal/*`, gắn `X-Request-ID`.
- **`mailpit`** (`:8025`): Máy chủ SMTP giả lập để xem email OTP trực tiếp trên trình duyệt.

Xem chi tiết kiến trúc, sơ đồ Mermaid và giải thích thiết kế tại [docs/architecture.md](docs/architecture.md).

---

## 1. Khởi chạy nhanh bằng Docker Compose

Yêu cầu: đã cài Docker Desktop.

```bash
# (Tùy chọn) tạo file .env từ mẫu
cp .env.example .env

# Build và chạy toàn bộ 4 service + Gateway + Mailpit
docker compose up -d --build
```

### Các địa chỉ truy cập sau khi chạy

| Thành phần | URL | Ghi chú |
|---|---|---|
| **Ứng dụng Web (API Gateway)** | http://localhost:8080 | Điểm vào chính (Đăng nhập, Cửa hàng, Đơn hàng, Ví, Admin) |
| **Hộp thư xem OTP (Mailpit)** | http://localhost:8025 | Xem mã OTP gửi qua email khi đăng ký hoặc thanh toán bằng ví |
| **Swagger — User Service** | http://localhost:8000/docs | Tài liệu OpenAPI (FastAPI) |
| **Swagger — Product Service** | http://localhost:8001/docs | Tài liệu OpenAPI (FastAPI) |
| **Swagger — Order Service** | http://localhost:5002/swagger | Tài liệu OpenAPI (ASP.NET Core) |
| **Swagger — Payment Service** | http://localhost:5003/swagger | Tài liệu OpenAPI (ASP.NET Core) |

**Tài khoản Admin mặc định (tự seed khi khởi động Docker):**
- Email: `admin@shop.local`
- Mật khẩu: `Admin@123`
- Sản phẩm mẫu được tự tạo sẵn ở `product-service`; mỗi tài khoản mới bắt đầu với số dư ví **0₫** (nạp tiền bằng mã QR do Admin cấu hình và chờ Admin xác nhận).

Dừng hệ thống:
```bash
docker compose down          # giữ nguyên dữ liệu DB trong volumes
docker compose down -v       # xóa luôn volumes để reset dữ liệu sạch
```

---

## 2. Chạy phát triển cục bộ (không dùng Docker)

Mở 4 terminal riêng biệt:

```bash
# Terminal 1 - User Service (cổng 8000)
uvicorn main:app --reload --port 8000

# Terminal 2 - Product Service (cổng 8001)
cd product-service && uvicorn main:app --reload --port 8001

# Terminal 3 - Payment Service (cổng 5003)
dotnet run --project PaymentService

# Terminal 4 - Order Service (cổng 5002)
dotnet run --project OrderService
```

---

## 3. Kiểm thử tự động & Demo Concurrency

### A. Bộ Integration / E2E / Concurrency Test bằng xUnit (.NET)
```bash
dotnet test tests/Microservices.Tests/Microservices.Tests.csproj
```

### B. Demo Concurrency trực tiếp trên Docker Compose
Sau khi chạy `docker compose up -d --build`:
```bash
python tests/demo_concurrency.py
```
Script tự động gọi qua API Gateway tới cả 4 service, đọc OTP từ Mailpit và chứng minh các kịch bản: chống oversell kho (`product-service`), chống double-pay/confirm trùng (`payment-service`), chống âm ví khi nhiều đơn xác nhận cùng lúc (`payment-service`), và bù trừ Saga hoàn kho + hoàn tiền khi hủy đơn (`order-service`).

---

## 4. Cấu trúc thư mục

```text
.
├── main.py, database.py, auth.py, notifications.py   # 1. user-service (Python FastAPI :8000)
├── Dockerfile, requirements.txt
├── product-service/                                   # 2. product-service (Python FastAPI :8001)
│   ├── main.py, database.py, auth.py
│   └── Dockerfile, requirements.txt
├── OrderService/                                      # 3. order-service (C# ASP.NET Core :5002)
│   ├── Controllers/, Services/, Domain/, Data/, Infrastructure/, Contracts/
│   └── Dockerfile
├── PaymentService/                                    # 4. payment-service (C# ASP.NET Core :5003)
│   ├── Controllers/, Services/, Domain/, Data/, Infrastructure/, Contracts/
│   └── Dockerfile
├── frontend/                                          # Giao diện web (HTML/JS)
│   ├── js/api.js                                      # Tự nhận diện Gateway (:8080) hoặc dev local
│   ├── index.html                                     # Đăng nhập / Đăng ký OTP / Google SSO
│   ├── shop.html                                      # Cửa hàng (lọc danh mục/tìm kiếm), Giỏ, Đơn, Modal OTP, Ví
│   ├── user.html                                      # Hồ sơ, Địa chỉ, Đơn hàng gần đây
│   └── admin.html                                     # Quản lý User, Sản phẩm, Đơn hàng, Thanh toán & Ví, Doanh thu
├── gateway/nginx.conf                                 # API Gateway (Nginx :8080)
├── tests/
│   ├── Microservices.Tests/                           # xUnit Integration + E2E + Concurrency tests (14 tests)
│   └── demo_concurrency.py                            # Script demo trực tiếp trên Docker
├── docs/architecture.md                               # Sơ đồ kiến trúc & giải thích thiết kế
├── docker-compose.yml
└── .env.example
```
