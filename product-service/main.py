import json
import logging
import os
import time
import uuid
from typing import Optional

from fastapi import Depends, FastAPI, HTTPException, Request
from fastapi.middleware.cors import CORSMiddleware
from pydantic import BaseModel, Field
from sqlalchemy import update
from sqlalchemy.exc import IntegrityError
from sqlalchemy.orm import Session

from auth import require_admin, require_internal
from database import Product, SessionLocal, StockReservation, get_db, init_db

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s [product-service] %(message)s")
logger = logging.getLogger("product-service")

app = FastAPI(title="E-commerce Product Service")

app.add_middleware(
    CORSMiddleware,
    allow_origins=["*"],
    allow_credentials=True,
    allow_methods=["*"],
    allow_headers=["*"],
    expose_headers=["X-Request-ID"],
)


class ProductCreate(BaseModel):
    name: str = Field(min_length=1, max_length=256)
    description: Optional[str] = ""
    price: float = Field(ge=0)
    stock: int = Field(default=0, ge=0)
    category: Optional[str] = "General"
    image_url: Optional[str] = ""
    sizes: Optional[str] = ""
    is_active: bool = True


class ProductUpdate(BaseModel):
    name: Optional[str] = Field(default=None, min_length=1, max_length=256)
    description: Optional[str] = None
    price: Optional[float] = Field(default=None, ge=0)
    stock: Optional[int] = Field(default=None, ge=0)
    category: Optional[str] = None
    image_url: Optional[str] = None
    sizes: Optional[str] = None
    is_active: Optional[bool] = None


class ReserveItem(BaseModel):
    product_id: int = Field(gt=0)
    quantity: int = Field(gt=0, le=1000)
    size: Optional[str] = Field(default="", max_length=32)


class ReserveRequest(BaseModel):
    reservation_id: str = Field(min_length=8, max_length=64)
    items: list[ReserveItem] = Field(min_length=1)


class ReleaseRequest(BaseModel):
    reservation_id: str = Field(min_length=8, max_length=64)


def seed_demo_products():
    if os.getenv("SEED_DEMO_PRODUCTS", "false").lower() != "true":
        return
    db = SessionLocal()
    try:
        if db.query(Product).first():
            return
        db.add_all([
            Product(
                name="Giày đá bóng Nike Mercurial Vapor 15 TF",
                description="Đế TF bám sân cỏ nhân tạo, upper siêu nhẹ ôm chân.",
                price=890000,
                stock=15,
                category="Giày sân cỏ nhân tạo",
                sizes="39, 40, 41, 42, 43",
                is_active=True,
            ),
            Product(
                name="Bộ quần áo bóng đá thoáng khí Pro",
                description="Chất liệu thun lạnh co giãn 4 chiều, thấm hút mồ hôi nhanh.",
                price=250000,
                stock=40,
                category="Quần áo bóng đá",
                sizes="S, M, L, XL",
                is_active=True,
            ),
            Product(
                name="Trái bóng đá Động Lực UHV 2.07 Số 5",
                description="Chuẩn thi đấu FIFA Quality, độ nảy ổn định.",
                price=450000,
                stock=25,
                category="Trái bóng",
                sizes="",
                is_active=True,
            ),
            Product(
                name="Balo thể thao đựng giày 2 ngăn",
                description="Vải chống thấm nước, có ngăn đựng giày riêng tiện lợi.",
                price=180000,
                stock=30,
                category="Balo - Vớ - Lót giày",
                sizes="",
                is_active=True,
            ),
        ])
        db.commit()
    finally:
        db.close()


@app.on_event("startup")
def on_startup():
    init_db()
    seed_demo_products()


@app.middleware("http")
async def request_context(request: Request, call_next):
    rid = request.headers.get("x-request-id") or uuid.uuid4().hex
    started = time.perf_counter()
    response = await call_next(request)
    response.headers["X-Request-ID"] = rid
    if request.url.path != "/health":
        logger.info(
            "request_id=%s %s %s -> %s (%.1f ms)",
            rid, request.method, request.url.path, response.status_code, (time.perf_counter() - started) * 1000,
        )
    return response


@app.get("/health")
def health():
    return {"service": "product-service", "status": "ok"}


# ==================== PUBLIC & ADMIN PRODUCT APIs ====================

# 1. Lấy danh sách sản phẩm (hỗ trợ lọc theo category, active_only, search)
@app.get("/products")
def get_products(
    category: Optional[str] = None,
    active_only: bool = False,
    search: Optional[str] = None,
    db: Session = Depends(get_db),
):
    query = db.query(Product)
    if active_only:
        query = query.filter(Product.is_active.is_(True))
    if category:
        query = query.filter(Product.category == category)
    if search:
        query = query.filter(Product.name.ilike(f"%{search.strip()}%"))
    return query.order_by(Product.id).all()


# 2. Xem chi tiết 1 sản phẩm
@app.get("/products/{product_id}")
def get_product(product_id: int, db: Session = Depends(get_db)):
    product = db.query(Product).filter(Product.id == product_id).first()
    if not product:
        raise HTTPException(status_code=404, detail="Không tìm thấy sản phẩm")
    return product


# 3. Admin API: Thêm sản phẩm mới
@app.post("/products", status_code=201)
def create_product(
    product: ProductCreate,
    db: Session = Depends(get_db),
    _admin: dict = Depends(require_admin),
):
    new_product = Product(**product.model_dump())
    db.add(new_product)
    db.commit()
    db.refresh(new_product)
    return new_product


# 4. Admin API: Cập nhật sản phẩm (cho phép mở bán lại sản phẩm đã ngừng kinh doanh)
@app.put("/products/{product_id}")
def update_product(
    product_id: int,
    product_in: ProductUpdate,
    db: Session = Depends(get_db),
    _admin: dict = Depends(require_admin),
):
    db_product = db.query(Product).filter(Product.id == product_id).first()
    if not db_product:
        raise HTTPException(status_code=404, detail="Không tìm thấy sản phẩm")

    update_data = product_in.model_dump(exclude_unset=True)
    for field, value in update_data.items():
        setattr(db_product, field, value)

    db.commit()
    db.refresh(db_product)
    return db_product


# 5. Admin API: Xóa mềm sản phẩm (Soft Delete)
@app.delete("/products/{product_id}")
def delete_product(
    product_id: int,
    db: Session = Depends(get_db),
    _admin: dict = Depends(require_admin),
):
    product = db.query(Product).filter(Product.id == product_id).first()
    if not product:
        raise HTTPException(status_code=404, detail="Không tìm thấy sản phẩm")

    product.is_active = False
    db.commit()
    return {"message": "Đã ngừng kinh doanh sản phẩm thành công"}


# ==================== INTERNAL INVENTORY API (SAGA) ====================

@app.post("/internal/inventory/reserve", dependencies=[Depends(require_internal)])
def reserve_stock(req: ReserveRequest, db: Session = Depends(get_db)):
    """Giữ hàng nguyên tử (all-or-nothing) và trả về giá chuẩn từ server.

    - Chống oversell: UPDATE ... WHERE is_active = 1 AND stock >= qty chạy nguyên tử trong DB,
      nếu 1 dòng thiếu hàng hoặc ngừng kinh doanh thì rollback toàn bộ.
    - Idempotent: cùng reservation_id gọi lại sẽ trả kết quả cũ, không trừ kho lần 2.
    """
    existing = db.get(StockReservation, req.reservation_id)
    if existing:
        if existing.status == "reserved":
            return json.loads(existing.items)
        raise HTTPException(status_code=409, detail="Reservation đã được giải phóng")

    # Gộp số lượng theo (product_id, size) để giữ dòng size riêng, nhưng trừ tồn kho theo tổng mỗi product_id
    grouped_lines: dict[tuple[int, str], int] = {}
    qty_by_product: dict[int, int] = {}
    for it in req.items:
        sz = (it.size or "").strip()
        grouped_lines[(it.product_id, sz)] = grouped_lines.get((it.product_id, sz), 0) + it.quantity
        qty_by_product[it.product_id] = qty_by_product.get(it.product_id, 0) + it.quantity

    try:
        prods: dict[int, Product] = {}
        for pid, total_qty in qty_by_product.items():
            res = db.execute(
                update(Product)
                .where(Product.id == pid, Product.is_active.is_(True), Product.stock >= total_qty)
                .values(stock=Product.stock - total_qty)
                .execution_options(synchronize_session=False)
            )
            if res.rowcount != 1:
                db.rollback()
                prod = db.query(Product).filter(Product.id == pid).first()
                if not prod:
                    raise HTTPException(status_code=404, detail=f"Không tìm thấy sản phẩm #{pid}")
                if not prod.is_active:
                    raise HTTPException(status_code=409, detail=f"Sản phẩm '{prod.name}' đã ngừng kinh doanh")
                raise HTTPException(status_code=409, detail=f"Sản phẩm '{prod.name}' không đủ tồn kho")
            prods[pid] = db.query(Product).filter(Product.id == pid).first()

        # Kiểm tra hợp lệ size đối với các sản phẩm có cấu hình sizes
        lines = []
        for (pid, sz), qty in grouped_lines.items():
            prod = prods[pid]
            allowed_sizes = [s.strip() for s in (prod.sizes or "").replace(";", ",").replace("\n", ",").split(",") if s.strip()]
            if allowed_sizes:
                if not sz:
                    db.rollback()
                    raise HTTPException(status_code=400, detail=f"Vui lòng chọn size cho sản phẩm '{prod.name}'")
                matched = next((s for s in allowed_sizes if s.lower() == sz.lower()), None)
                if not matched:
                    db.rollback()
                    raise HTTPException(status_code=400, detail=f"Size '{sz}' không hợp lệ cho '{prod.name}' (hỗ trợ: {', '.join(allowed_sizes)})")
                sz = matched
            lines.append({
                "product_id": pid,
                "name": prod.name,
                "unit_price": int(round(prod.price)),
                "quantity": qty,
                "size": sz or None,
            })

        db.add(StockReservation(id=req.reservation_id, status="reserved", items=json.dumps(lines)))
        db.commit()
        return lines
    except IntegrityError:
        db.rollback()
        existing = db.get(StockReservation, req.reservation_id)
        if existing and existing.status == "reserved":
            return json.loads(existing.items)
        raise HTTPException(status_code=409, detail="Reservation xung đột")


@app.post("/internal/inventory/release", dependencies=[Depends(require_internal)])
def release_stock(req: ReleaseRequest, db: Session = Depends(get_db)):
    """Hoàn kho (compensation). Idempotent: chỉ hoàn đúng 1 lần.

    Nếu reservation chưa tồn tại (reserve bị timeout) -> ghi 'tombstone' để reserve đến muộn bị từ chối.
    """
    existing = db.get(StockReservation, req.reservation_id)
    if existing is None:
        try:
            db.add(StockReservation(id=req.reservation_id, status="released", items="[]"))
            db.commit()
        except IntegrityError:
            db.rollback()
            existing = db.get(StockReservation, req.reservation_id)
        else:
            return {"status": "released", "restored": False}

    claimed = db.execute(
        update(StockReservation)
        .where(StockReservation.id == req.reservation_id, StockReservation.status == "reserved")
        .values(status="released")
        .execution_options(synchronize_session=False)
    )
    if claimed.rowcount == 1:
        for line in json.loads(existing.items):
            db.execute(
                update(Product)
                .where(Product.id == line["product_id"])
                .values(stock=Product.stock + line["quantity"])
                .execution_options(synchronize_session=False)
            )
        db.commit()
        return {"status": "released", "restored": True}
    db.rollback()
    return {"status": "released", "restored": False}
