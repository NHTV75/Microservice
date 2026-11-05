from sqlalchemy.ext.asyncio import create_async_engine, AsyncSession
from sqlalchemy.orm import declarative_base, sessionmaker
from sqlalchemy import Column, Integer, String, Boolean
from sqlalchemy import Column, Integer, String, Boolean, DateTime
from datetime import datetime

# 1. Tạo file database sqlite+aiosqlite
SQLALCHEMY_DATABASE_URL = "sqlite+aiosqlite:///./user_service.db"

# 2. Sử dụng create_async_engine
engine = create_async_engine(SQLALCHEMY_DATABASE_URL, connect_args={"check_same_thread": False})

# 3. Chuyển sessionmaker sang dùng AsyncSession
SessionLocal = sessionmaker(autocommit=False, autoflush=False, bind=engine, class_=AsyncSession)
Base = declarative_base()

# Model Database
class User(Base):
    __tablename__ = "users"

    id = Column(Integer, primary_key=True, index=True)
    email = Column(String, unique=True, index=True)

    # Đăng nhập đa định dạng
    username = Column(String, unique=True, index=True, nullable=True)
    phone = Column(String, unique=True, index=True, nullable=True)

    hashed_password = Column(String)
    is_active = Column(Boolean, default=True)

    # Phân quyền (mặc định là 'user', admin sẽ mang giá trị 'admin')
    role = Column(String, default="user")

class Product(Base):
    __tablename__ = "products"

    id = Column(Integer, primary_key=True, index=True)
    name = Column(String, index=True)
    price = Column(Integer)
    stock = Column(Integer)

class Order(Base):
    __tablename__ = "orders"

    id = Column(Integer, primary_key=True, index=True)
    user_id = Column(Integer, index=True) # Lưu ID của người mua
    total_amount = Column(Integer) # Tổng tiền đơn hàng
    status = Column(String, default="Chờ xác nhận") # Các trạng thái: Chờ xác nhận, Đang giao, Hoàn thành, Đã hủy
    created_date = Column(DateTime, default=datetime.utcnow)

class Address(Base):
    __tablename__ = "addresses"

    id = Column(Integer, primary_key=True, index=True)
    user_id = Column(Integer, index=True) # Liên kết với ID của User
    last_name = Column(String)
    first_name = Column(String)
    company = Column(String, nullable=True)
    address_line1 = Column(String)
    address_line2 = Column(String, nullable=True)
    country = Column(String)
    phone = Column(String)
    is_default = Column(Boolean, default=False)


# 4. Tạo hàm Async để khởi tạo bảng thay vì gọi trực tiếp Base.metadata.create_all
async def init_db():
    async with engine.begin() as conn:
        await conn.run_sync(Base.metadata.create_all)

# 5. Dependency cấp DB session dạng Async
async def get_db():
    async with SessionLocal() as db:
        yield db