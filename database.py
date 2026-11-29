from sqlalchemy import create_engine, Column, Integer, String, Float, Boolean, Text, text
from sqlalchemy.ext.declarative import declarative_base
from sqlalchemy.orm import sessionmaker

DATABASE_URL = "sqlite:///./product_service.db"

engine = create_engine(DATABASE_URL, connect_args={"check_same_thread": False})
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
    is_active = Column(Boolean, default=True)  # Dùng cho Soft Delete


Base.metadata.create_all(bind=engine)

# Tự động thêm cột sizes nếu file product_service.db đã tồn tại từ trước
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