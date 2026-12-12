import os

from sqlalchemy import Boolean, Column, Integer, String, event, text
from sqlalchemy.ext.asyncio import AsyncSession, create_async_engine
from sqlalchemy.orm import declarative_base, sessionmaker

# 1. Tạo file database sqlite+aiosqlite
SQLALCHEMY_DATABASE_URL = os.getenv("DATABASE_URL", "sqlite+aiosqlite:///./user_service.db")

# 2. Sử dụng create_async_engine
engine = create_async_engine(SQLALCHEMY_DATABASE_URL, connect_args={"check_same_thread": False, "timeout": 30})


@event.listens_for(engine.sync_engine, "connect")
def _sqlite_pragmas(dbapi_conn, _):
    # WAL + busy_timeout: nhiều request ghi đồng thời không bị "database is locked"
    cur = dbapi_conn.cursor()
    cur.execute("PRAGMA journal_mode=WAL")
    cur.execute("PRAGMA busy_timeout=30000")
    cur.close()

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

class Address(Base):
    __tablename__ = "addresses"

    id = Column(Integer, primary_key=True, index=True)
    user_id = Column(Integer, index=True) # Liên kết với ID của User
    last_name = Column(String)
    first_name = Column(String)
    company = Column(String, nullable=True)
    address_line1 = Column(String)
    address_line2 = Column(String, nullable=True)
    country = Column(String, nullable=True, default="")
    phone = Column(String)
    note = Column(String, nullable=True)
    is_default = Column(Boolean, default=False)


# 4. Tạo hàm Async để khởi tạo bảng thay vì gọi trực tiếp Base.metadata.create_all
async def init_db():
    async with engine.begin() as conn:
        await conn.run_sync(Base.metadata.create_all)
        res = await conn.execute(text("PRAGMA table_info(addresses)"))
        cols = [row[1] for row in res.fetchall()]
        if "note" not in cols:
            await conn.execute(text("ALTER TABLE addresses ADD COLUMN note VARCHAR"))

# 5. Dependency cấp DB session dạng Async
async def get_db():
    async with SessionLocal() as db:
        yield db
