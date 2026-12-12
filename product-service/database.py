import os
from datetime import datetime

from sqlalchemy import Boolean, Column, DateTime, Float, Integer, String, Text, create_engine, event, text
from sqlalchemy.orm import declarative_base, sessionmaker

DATABASE_URL = os.getenv("DATABASE_URL", "sqlite:///./product_service.db")

engine = create_engine(
    DATABASE_URL,
    connect_args={"check_same_thread": False, "timeout": 30},
)


@event.listens_for(engine, "connect")
def _sqlite_pragmas(dbapi_conn, _):
    # WAL + busy_timeout: nhiều request giữ/hoàn kho đồng thời không bị "database is locked"
    cur = dbapi_conn.cursor()
    cur.execute("PRAGMA journal_mode=WAL")
    cur.execute("PRAGMA busy_timeout=30000")
    cur.close()


SessionLocal = sessionmaker(autocommit=False, autoflush=False, bind=engine)
Base = declarative_base()


class Product(Base):
    __tablename__ = "products"

    id = Column(Integer, primary_key=True, index=True)
    name = Column(String, index=True, nullable=False)
    description = Column(String, default="")
    price = Column(Float, nullable=False)
    stock = Column(Integer, default=0)
    category = Column(String, index=True, default="General")
    image_url = Column(Text, default="")
    sizes = Column(String, default="")
    is_active = Column(Boolean, default=True)  # Soft Delete


class StockReservation(Base):
    """Giữ hàng cho saga đặt hàng: reserved -> released (id = reservation_id do order-service sinh)."""
    __tablename__ = "stock_reservations"

    id = Column(String, primary_key=True)
    status = Column(String, default="reserved", index=True)
    items = Column(Text, default="[]")
    created_at = Column(DateTime, default=datetime.utcnow)


def init_db():
    Base.metadata.create_all(bind=engine)
    # Tự động thêm cột sizes nếu file product_service.db đã tồn tại từ bản cũ
    with engine.begin() as conn:
        cols = [row[1] for row in conn.execute(text("PRAGMA table_info(products)")).fetchall()]
        if "sizes" not in cols:
            conn.execute(text("ALTER TABLE products ADD COLUMN sizes VARCHAR DEFAULT ''"))


def get_db():
    db = SessionLocal()
    try:
        yield db
    finally:
        db.close()
