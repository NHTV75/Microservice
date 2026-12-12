import hmac
import logging
import os
import random
import time
import uuid
from datetime import timedelta
from typing import Optional

from authlib.integrations.starlette_client import OAuth
from fastapi import Depends, FastAPI, Form, Header, HTTPException, status
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import RedirectResponse
from fastapi.security import OAuth2PasswordBearer
from fastapi.staticfiles import StaticFiles
from jose import JWTError, jwt
from pydantic import BaseModel, EmailStr, Field
from sqlalchemy import or_, update
from sqlalchemy.ext.asyncio import AsyncSession
from sqlalchemy.future import select
from starlette.middleware.sessions import SessionMiddleware
from starlette.requests import Request

from auth import ALGORITHM, SECRET_KEY, create_access_token, get_password_hash, verify_password
from database import Address, SessionLocal, User, get_db, init_db
from notifications import OTPStore, send_email

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s [user-service] %(message)s")
logger = logging.getLogger("user-service")

app = FastAPI(title="E-commerce User Service")

app.add_middleware(SessionMiddleware, secret_key=os.getenv("SESSION_SECRET", "mot_chuoi_bi_mat_bat_ky_cho_session"))
# Cấu hình OAuth
oauth = OAuth()
oauth.register(
    name='google',
    client_id=os.getenv('GOOGLE_CLIENT_ID', ''),
    client_secret=os.getenv('GOOGLE_CLIENT_SECRET', ''),
    server_metadata_url='https://accounts.google.com/.well-known/openid-configuration',
    client_kwargs={'scope': 'openid email profile'}
)

app.add_middleware(
    CORSMiddleware,
    allow_origins=["*"], # Cho phép mọi trang web gọi vào API này (Lên thực tế sẽ thay bằng tên miền của bạn)
    allow_credentials=True,
    allow_methods=["*"],
    allow_headers=["*"],
)

# Tạo bảng tự động và seed tài khoản admin khi FastAPI khởi động
@app.on_event("startup")
async def on_startup():
    await init_db()
    await seed_demo_data()

# Mở rộng Schema để trả về dữ liệu
class UserResponse(BaseModel):
    id: int
    email: str
    role: str
    is_active: bool

    class Config:
        from_attributes = True


# Khai báo Schema nhận dữ liệu từ Admin
class UserCreateByAdmin(BaseModel):
    email: EmailStr
    password: str = Field(..., min_length=8) # Ràng buộc mật khẩu >= 8 ký tự
    role: str = "user"
    is_active: bool = True

class UserUpdateByAdmin(BaseModel):
    role: str
    is_active: bool

# Cập nhật Schema đăng ký để nhận thêm username và phone
class UserCreate(BaseModel):
    email: EmailStr
    password: str
    username: Optional[str] = None
    phone: Optional[str] = None

# Khai báo scheme để FastAPI biết Token nằm ở đâu
oauth2_scheme = OAuth2PasswordBearer(tokenUrl="login")

# --- 1. DEPENDENCY KIỂM TRA USER ---
async def get_current_user(token: str = Depends(oauth2_scheme), db: AsyncSession = Depends(get_db)):
    try:
        payload = jwt.decode(token, SECRET_KEY, algorithms=[ALGORITHM])
        email: str = payload.get("sub")
        if email is None:
            raise HTTPException(status_code=401, detail="Token không hợp lệ")
    except JWTError:
        raise HTTPException(status_code=401, detail="Xác thực thất bại")

    # Cú pháp truy vấn MỚI (Async)
    result = await db.execute(select(User).where(User.email == email))
    user = result.scalars().first()

    if user is None:
        raise HTTPException(status_code=401, detail="Người dùng không tồn tại")
    if not user.is_active:
        raise HTTPException(status_code=401, detail="Tài khoản của bạn đã bị khóa. Vui lòng liên hệ shop!")
    return user


# --- 2. DEPENDENCY KIỂM TRA ADMIN ---
# (Nên thêm async vào hàm dependency này luôn cho đồng bộ)
async def get_current_admin(current_user: User = Depends(get_current_user)):
    if current_user.role != "admin":
        raise HTTPException(status_code=403, detail="Không có quyền truy cập. Yêu cầu quyền Admin!")
    return current_user

# API 1: Đăng ký tài khoản
@app.post("/register", status_code=status.HTTP_201_CREATED)
async def register(user: UserCreate, db: AsyncSession = Depends(get_db)):
    # Thay db.query(...) bằng await db.execute(select(...))
    result = await db.execute(
        select(User).where(
            or_(
                User.email == user.email,
                User.username == user.username if user.username else False,
                User.phone == user.phone if user.phone else False
            )
        )
    )
    db_user = result.scalars().first()

    if db_user:
        raise HTTPException(status_code=400, detail="Tài khoản, SĐT hoặc Email đã tồn tại.")

    hashed_password = get_password_hash(user.password)
    new_user = User(
        email=user.email,
        username=user.username,
        phone=user.phone,
        hashed_password=hashed_password
    )

    db.add(new_user)
    await db.commit()  # Phải có await khi commit
    return {"message": "Tạo tài khoản thành công!"}


# API 2: Đăng nhập
@app.post("/login")
async def login(
    username: str = Form(...),
    password: str = Form(...),
    remember: bool = Form(False),
    db: AsyncSession = Depends(get_db)
):
    result = await db.execute(
        select(User).where(
            or_(
                User.email == username,
                User.phone == username,
                User.username == username
            )
        )
    )
    user = result.scalars().first()

    if not user or not verify_password(password, user.hashed_password):
        raise HTTPException(status_code=401, detail="Sai thông tin đăng nhập")

    # THÊM KIỂM TRA KHÓA TÀI KHOẢN Ở ĐÂY
    if not user.is_active:
        raise HTTPException(status_code=403, detail="Tài khoản bị khóa. Vui lòng liên hệ shop!!")

    if remember:
        expires = timedelta(days=30)
    else:
        expires = timedelta(minutes=30)

    access_token = create_access_token(data={"sub": user.email, "role": user.role}, expires_delta=expires)
    return {
        "access_token": access_token,
        "token_type": "bearer",
        "role": user.role,
        "email": user.email
    }


# --- LƯU TRỮ OTP TẠM THỜI (MOCK REDIS) ---
# Cấu trúc: {"email_hoac_sdt": "123456"}
otp_store = OTPStore()

class OTPRequest(BaseModel):
    contact: str
    method: str  # 'email' hoặc 'sms'

class VerifyRegisterRequest(BaseModel):
    user_data: UserCreate
    otp_code: str

class CheckUserRequest(BaseModel):
    contact: str

class ResetPasswordRequest(BaseModel):
    contact: str
    otp_code: str
    new_password: str

# Model nhận dữ liệu kiểm tra đăng ký
class CheckRegisterRequest(BaseModel):
    email: str
    username: Optional[str] = None
    phone: Optional[str] = None

class AddressCreate(BaseModel):
    last_name: str
    first_name: str
    address_line1: str
    phone: str
    note: Optional[str] = None
    company: Optional[str] = None
    address_line2: Optional[str] = None
    country: Optional[str] = ""
    is_default: bool = False

class AddressResponse(AddressCreate):
    id: int
    user_id: int

    class Config:
        from_attributes = True


# Schema nhận dữ liệu cập nhật
class UserProfileUpdate(BaseModel):
    username: str
    phone: str



# API 3: Yêu cầu gửi OTP
@app.post("/send-otp")
def send_otp(request: OTPRequest):
    # Tạo mã OTP ngẫu nhiên 6 số
    otp_code = str(random.randint(100000, 999999))

    # Lưu vào bộ nhớ tạm
    otp_store[request.contact] = otp_code

    # Tại đây: Gọi API của Twilio (gửi SMS) hoặc SMTP (gửi Email) trong thực tế.
    # Để test, chúng ta sẽ in thẳng OTP ra màn hình Terminal PyCharm
    print(f"\n[HỆ THỐNG] Đã gửi mã OTP: {otp_code} qua {request.method.upper()} tới {request.contact}\n")

    if request.method.lower() == 'email':
        send_email(request.contact, "Mã OTP xác thực", f"Mã OTP của bạn là {otp_code}. Có hiệu lực 5 phút, không chia sẻ cho bất kỳ ai.")

    return {"message": "Đã gửi mã OTP thành công"}


# API 4: Xác nhận OTP và Ghi dữ liệu Đăng ký
@app.post("/verify-register", status_code=status.HTTP_201_CREATED)
async def verify_and_register(request: VerifyRegisterRequest, db: AsyncSession = Depends(get_db)):
    user_info = request.user_data

    saved_otp = None
    if user_info.email and user_info.email in otp_store:
        saved_otp = otp_store[user_info.email]
    elif user_info.phone and user_info.phone in otp_store:
        saved_otp = otp_store[user_info.phone]

    if not saved_otp or saved_otp != request.otp_code:
        raise HTTPException(status_code=400, detail="Mã OTP không chính xác hoặc đã hết hạn")

    # Cập nhật truy vấn Async
    result = await db.execute(
        select(User).where(
            or_(
                User.email == user_info.email if user_info.email else False,
                User.username == user_info.username if user_info.username else False,
                User.phone == user_info.phone if user_info.phone else False
            )
        )
    )
    db_user = result.scalars().first()

    if db_user:
        raise HTTPException(status_code=400, detail="Tài khoản, SĐT hoặc Email đã tồn tại.")

    hashed_password = get_password_hash(user_info.password)
    new_user = User(
        email=user_info.email,
        username=user_info.username,
        phone=user_info.phone,
        hashed_password=hashed_password
    )
    db.add(new_user)
    await db.commit() # Bắt buộc phải có await

    if user_info.email in otp_store: del otp_store[user_info.email]
    if user_info.phone in otp_store: del otp_store[user_info.phone]

    return {"message": "Tạo tài khoản thành công!"}


# API 5: Kiểm tra tài khoản tồn tại (dùng cho Quên mật khẩu)
@app.post("/check-user")
async def check_user(request: CheckUserRequest, db: AsyncSession = Depends(get_db)):
    # Cập nhật truy vấn Async
    result = await db.execute(
        select(User).where(
            or_(User.email == request.contact, User.phone == request.contact)
        )
    )
    user = result.scalars().first()

    if not user:
        raise HTTPException(status_code=404, detail="Tài khoản không tồn tại trên hệ thống")
    return {"message": "OK"}


# API 6: Đặt lại mật khẩu mới
@app.post("/reset-password")
async def reset_password(request: ResetPasswordRequest, db: AsyncSession = Depends(get_db)):
    # 1. Tìm user
    result = await db.execute(
        select(User).where(
            or_(User.email == request.contact, User.phone == request.contact)
        )
    )
    user = result.scalars().first()

    if not user:
        raise HTTPException(status_code=404, detail="Tài khoản không tồn tại")

    # 2. Kiểm tra OTP
    saved_otp = otp_store.get(request.contact)
    if not saved_otp or saved_otp != request.otp_code:
        raise HTTPException(status_code=400, detail="Mã OTP không chính xác hoặc đã hết hạn")

    # 3. Mã hóa & Cập nhật mật khẩu
    user.hashed_password = get_password_hash(request.new_password)
    await db.commit()  # Bắt buộc phải có await

    # 4. Xóa OTP sau khi dùng
    del otp_store[request.contact]
    return {"message": "Đặt lại mật khẩu thành công"}


# API 7: Kiểm tra thông tin đã tồn tại chưa (Dùng cho Đăng ký)
@app.post("/check-register-exists")
async def check_register_exists(request: CheckRegisterRequest, db: AsyncSession = Depends(get_db)):
    result = await db.execute(
        select(User).where(
            or_(
                User.email == request.email,
                User.username == request.username if request.username else False,
                User.phone == request.phone if request.phone else False
            )
        )
    )
    db_user = result.scalars().first()

    if db_user:
        raise HTTPException(status_code=400, detail="Email, Số điện thoại hoặc Tên đăng nhập đã được sử dụng!")

    return {"message": "Thông tin hợp lệ, có thể đăng ký"}

# --- CÁC API TEST PHÂN QUYỀN VÀ TRANG DASHBOARD ---
# API 8: API dành cho người dùng thường (Ai đăng nhập cũng vào được)
@app.get("/user/dashboard")
async def get_user_data(current_user: User = Depends(get_current_user)):
    return {"message": f"Chào User {current_user.email}! Đây là dữ liệu người dùng."}

# Trang admin
# API 9: API dành riêng cho Admin (Chỉ tài khoản có role='admin' mới vào được)
@app.get("/admin/dashboard")
async def get_admin_data(current_admin: User = Depends(get_current_admin)):
    return {"message": f"Chào ADMIN {current_admin.email}! Đây là trang quản trị thống kê."}

# API 10: API lấy danh sách người dùng
@app.get("/admin/users", response_model=list[UserResponse])
async def get_all_users(current_admin: User = Depends(get_current_admin), db: AsyncSession = Depends(get_db)):
    result = await db.execute(select(User))
    users = result.scalars().all()
    return users

# (Sản phẩm & Tồn kho đã tách sang product-service: port 8001)


# API 15: API Thêm tài khoản bởi Admin
@app.post("/admin/users")
async def create_user_by_admin(user: UserCreateByAdmin, current_admin: User = Depends(get_current_admin),
                               db: AsyncSession = Depends(get_db)):
    result = await db.execute(select(User).where(User.email == user.email))
    if result.scalars().first():
        raise HTTPException(status_code=400, detail="Email đã tồn tại")

    hashed_password = get_password_hash(user.password)
    new_user = User(
        email=user.email,
        hashed_password=hashed_password,
        role=user.role,
        is_active=user.is_active
    )
    db.add(new_user)
    await db.commit()
    return {"message": "Tạo tài khoản thành công"}


# API 16: API Sửa quyền/trạng thái tài khoản (Không cho phép đổi email/mật khẩu trực tiếp ở đây)
@app.put("/admin/users/{user_id}")
async def update_user_by_admin(user_id: int, user_update: UserUpdateByAdmin,
                               current_admin: User = Depends(get_current_admin), db: AsyncSession = Depends(get_db)):
    result = await db.execute(select(User).where(User.id == user_id))
    user = result.scalars().first()

    if not user:
        raise HTTPException(status_code=404, detail="Không tìm thấy người dùng")

    # Không cho phép admin tự khóa/hạ quyền chính mình để tránh lỗi mất quyền admin duy nhất
    if user.id == current_admin.id and (user_update.role != 'admin' or not user_update.is_active):
        raise HTTPException(status_code=400, detail="Không thể tự khóa hoặc hạ quyền chính mình!")

    user.role = user_update.role
    user.is_active = user_update.is_active
    await db.commit()
    return {"message": "Cập nhật tài khoản thành công"}


# API 17: API Xóa tài khoản
@app.delete("/admin/users/{user_id}")
async def delete_user_by_admin(user_id: int, current_admin: User = Depends(get_current_admin),
                               db: AsyncSession = Depends(get_db)):
    result = await db.execute(select(User).where(User.id == user_id))
    user = result.scalars().first()

    if not user:
        raise HTTPException(status_code=404, detail="Không tìm thấy người dùng")

    if user.id == current_admin.id:
        raise HTTPException(status_code=400, detail="Không thể tự xóa chính mình!")

    await db.delete(user)
    await db.commit()
    return {"message": "Xóa tài khoản thành công"}


# (Đơn hàng đã chuyển sang order-service: /api/orders)

# Trang user
# API 20: API Lấy thông tin cá nhân của User đang đăng nhập
@app.get("/user/profile")
async def get_user_profile(current_user: User = Depends(get_current_user)):
    return {
        "email": current_user.email,
        "username": current_user.username or "Chưa cập nhật",
        "phone": current_user.phone or "Chưa cập nhật"
    }

# API 21: API Lấy danh sách địa chỉ của User đó
@app.get("/user/addresses", response_model=list[AddressResponse])
async def get_user_addresses(current_user: User = Depends(get_current_user), db: AsyncSession = Depends(get_db)):
    result = await db.execute(select(Address).where(Address.user_id == current_user.id))
    return result.scalars().all()

# API 22: API Thêm địa chỉ mới
@app.post("/user/addresses")
async def add_user_address(address: AddressCreate, current_user: User = Depends(get_current_user),
                           db: AsyncSession = Depends(get_db)):
    # Nếu user đặt địa chỉ mới làm mặc định, phải tắt mặc định của các địa chỉ cũ đi
    if address.is_default:
        # Kiểm tra xem SĐT này đã có ai dùng chưa (ngoại trừ chính user hiện tại)
        check_phone = await db.execute(select(User).where(User.phone == address.phone, User.id != current_user.id))
        if check_phone.scalars().first():
            raise HTTPException(status_code=400,
                                detail="Số điện thoại trong địa chỉ đã được liên kết với tài khoản khác!")
        await db.execute(
            update(Address)
            .where(Address.user_id == current_user.id)
            .values(is_default=False)
        )
        # Cập nhật ngược lại thông tin cho tài khoản
        current_user.username = f"{address.last_name} {address.first_name}"
        current_user.phone = address.phone

    new_address = Address(
        user_id=current_user.id,
        last_name=address.last_name,
        first_name=address.first_name,
        company=address.company,
        address_line1=address.address_line1,
        address_line2=address.address_line2,
        country=address.country or "",
        phone=address.phone,
        note=address.note,
        is_default=address.is_default
    )
    db.add(new_address)
    await db.commit()
    return {"message": "Thêm địa chỉ thành công!"}


# API 23: API Sửa địa chỉ
@app.put("/user/addresses/{address_id}")
async def update_user_address(address_id: int, address_update: AddressCreate,
                              current_user: User = Depends(get_current_user), db: AsyncSession = Depends(get_db)):
    result = await db.execute(select(Address).where(Address.id == address_id, Address.user_id == current_user.id))
    address = result.scalars().first()

    if not address:
        raise HTTPException(status_code=404, detail="Không tìm thấy địa chỉ")

    # DÙNG address_update (dữ liệu mới) ĐỂ KIỂM TRA
    if address_update.is_default:
        # Kiểm tra xem SĐT MỚI này đã có ai dùng chưa
        check_phone = await db.execute(
            select(User).where(User.phone == address_update.phone, User.id != current_user.id))
        if check_phone.scalars().first():
            raise HTTPException(status_code=400,
                                detail="Số điện thoại trong địa chỉ đã được liên kết với tài khoản khác!")

        # Tắt mặc định cũ nếu có
        if not address.is_default:
            await db.execute(
                update(Address)
                .where(Address.user_id == current_user.id)
                .values(is_default=False)
            )
        # Cập nhật ngược lại thông tin cho tài khoản
        current_user.username = f"{address_update.last_name} {address_update.first_name}"
        current_user.phone = address_update.phone

    address.last_name = address_update.last_name
    address.first_name = address_update.first_name
    address.company = address_update.company
    address.address_line1 = address_update.address_line1
    address.address_line2 = address_update.address_line2
    address.country = address_update.country or ""
    address.phone = address_update.phone
    address.note = address_update.note
    address.is_default = address_update.is_default

    await db.commit()
    return {"message": "Cập nhật địa chỉ thành công"}


# API 24: API Xóa địa chỉ
@app.delete("/user/addresses/{address_id}")
async def delete_user_address(address_id: int, current_user: User = Depends(get_current_user),
                              db: AsyncSession = Depends(get_db)):
    result = await db.execute(select(Address).where(Address.id == address_id, Address.user_id == current_user.id))
    address = result.scalars().first()

    if not address:
        raise HTTPException(status_code=404, detail="Không tìm thấy địa chỉ")

    await db.delete(address)
    await db.commit()
    return {"message": "Xóa địa chỉ thành công"}

# API 25: API xử lý cập nhật
@app.put("/user/profile")
async def update_user_profile(profile_data: UserProfileUpdate, current_user: User = Depends(get_current_user),
                              db: AsyncSession = Depends(get_db)):
    # Ghi đè dữ liệu mới vào user đang đăng nhập
    current_user.username = profile_data.username
    current_user.phone = profile_data.phone

    await db.commit()  # Lưu vào Database
    return {"message": "Cập nhật thông tin thành công"}

# --- BỘ KHUNG API CHO GOOGLE (SSO) ---
@app.get("/login/google")
async def login_google(request: Request):
    # Trỏ URL về API callback
    redirect_uri = request.url_for('auth_google_callback')

    # Thêm tham số prompt='select_account' để ép hiện bảng chọn email
    return await oauth.google.authorize_redirect(request, redirect_uri, prompt="select_account")


@app.get("/auth/google/callback")
async def auth_google_callback(request: Request, db: AsyncSession = Depends(get_db)):
    # Lấy thông tin từ Google
    token = await oauth.google.authorize_access_token(request)
    user_info = token.get('userinfo')

    if not user_info:
        raise HTTPException(status_code=400, detail="Không lấy được thông tin từ Google")

    email = user_info.get("email")
    raw_username = user_info.get("name")

    # 1. Kiểm tra xem email này đã có trong database chưa
    result = await db.execute(select(User).where(User.email == email))
    user = result.scalars().first()

    if user and not user.is_active:
        # Đẩy về giao diện frontend kèm tham số error
        return RedirectResponse(url="/?error=Tài khoản bị khóa vui lòng liên hệ shop")

    # 2. Nếu chưa có -> Tự động đăng ký tài khoản mới
    if not user:
        # Xử lý đảm bảo username duy nhất bằng cách nối thêm 6 số ngẫu nhiên
        unique_username = f"{raw_username}_{random.randint(100000, 999999)}"

        random_password = get_password_hash("GoogleSSO_" + email)
        user = User(
            email=email,
            username=unique_username,
            hashed_password=random_password,
            role="user",
            is_active=True
        )
        db.add(user)
        await db.commit()
        await db.refresh(user)

    # 3. Tạo Access Token (JWT) giống như login bình thường
    expires = timedelta(days=30)
    access_token = create_access_token(data={"sub": user.email, "role": user.role}, expires_delta=expires)

    # 4. Redirect về Frontend (index.html) kèm theo token trên URL
    frontend_url = f"/?token={access_token}&email={user.email}&role={user.role}"
    return RedirectResponse(url=frontend_url)

INTERNAL_API_KEY = os.getenv("INTERNAL_API_KEY", "internal-dev-key")


async def require_internal(x_internal_key: str = Header(default="")):
    if not hmac.compare_digest(x_internal_key.encode(), INTERNAL_API_KEY.encode()):
        raise HTTPException(status_code=403, detail="Chỉ cho phép gọi nội bộ giữa các service")


@app.get("/health")
async def health():
    return {"service": "user-service", "status": "ok"}


# Kiểm tra phiên đăng nhập theo thời gian thực (bị khóa/xóa sẽ trả 401 ngay lập tức)
@app.get("/user/session")
async def check_session(current_user: User = Depends(get_current_user)):
    return {"active": True, "email": current_user.email, "role": current_user.role}


# API nội bộ cho product-service, order-service, payment-service kiểm tra trạng thái khóa/quyền
@app.get("/internal/users/status", dependencies=[Depends(require_internal)])
async def internal_user_status(email: str, db: AsyncSession = Depends(get_db)):
    result = await db.execute(select(User).where(User.email == email))
    user = result.scalars().first()
    if not user:
        return {"exists": False, "is_active": False, "role": None}
    return {"exists": True, "is_active": bool(user.is_active), "role": user.role}


# ====================================================================
# Seed tài khoản Admin demo (bật bằng biến môi trường) + log + request-id
# ====================================================================
async def seed_demo_data():
    admin_email = os.getenv("SEED_ADMIN_EMAIL")
    admin_password = os.getenv("SEED_ADMIN_PASSWORD")
    async with SessionLocal() as db:
        if admin_email and admin_password:
            found = (await db.execute(select(User).where(User.email == admin_email))).scalars().first()
            if not found:
                db.add(User(email=admin_email, username="admin", hashed_password=get_password_hash(admin_password),
                            role="admin", is_active=True))
                await db.commit()


@app.middleware("http")
async def request_context(request: Request, call_next):
    rid = request.headers.get("x-request-id") or uuid.uuid4().hex
    started = time.perf_counter()
    response = await call_next(request)
    response.headers["X-Request-ID"] = rid
    if request.url.path not in ("/health", "/user/session", "/internal/users/status"):
        logger.info("request_id=%s %s %s -> %s (%.1f ms)", rid, request.method, request.url.path,
                    response.status_code, (time.perf_counter() - started) * 1000)
    return response


app.mount("/", StaticFiles(directory="frontend", html=True), name="frontend")
