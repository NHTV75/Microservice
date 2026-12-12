import hmac
import json
import os
import urllib.error
import urllib.parse
import urllib.request

from fastapi import Depends, Header, HTTPException, status
from fastapi.security import OAuth2PasswordBearer
from jose import JWTError, jwt

SECRET_KEY = os.getenv("JWT_SECRET", "super_secret_key_chu_de_lo_la_toang")
ALGORITHM = "HS256"
INTERNAL_API_KEY = os.getenv("INTERNAL_API_KEY", "internal-dev-key")
USER_SERVICE_URL = os.getenv("USER_SERVICE_URL", "").rstrip("/")

oauth2_scheme = OAuth2PasswordBearer(tokenUrl="http://127.0.0.1:8000/login")


def _check_user_active(email: str) -> dict | None:
    """Hỏi user-service trạng thái khóa/quyền hiện tại của tài khoản."""
    if not USER_SERVICE_URL:
        return None
    url = f"{USER_SERVICE_URL}/internal/users/status?email={urllib.parse.quote(email)}"
    req = urllib.request.Request(url, headers={"X-Internal-Key": INTERNAL_API_KEY}, method="GET")
    try:
        with urllib.request.urlopen(req, timeout=3) as resp:
            return json.loads(resp.read().decode())
    except (urllib.error.URLError, TimeoutError):
        raise HTTPException(
            status_code=status.HTTP_503_SERVICE_UNAVAILABLE,
            detail="Không thể xác minh trạng thái tài khoản, vui lòng thử lại",
        )


def get_current_user(token: str = Depends(oauth2_scheme)):
    credentials_exception = HTTPException(
        status_code=status.HTTP_401_UNAUTHORIZED,
        detail="Token không hợp lệ hoặc đã hết hạn",
        headers={"WWW-Authenticate": "Bearer"},
    )
    try:
        payload = jwt.decode(token, SECRET_KEY, algorithms=[ALGORITHM])
        username: str = payload.get("sub")
        role: str = payload.get("role", "user")
        if username is None:
            raise credentials_exception
    except JWTError:
        raise credentials_exception

    info = _check_user_active(username)
    if info is not None:
        if not info.get("exists") or not info.get("is_active"):
            raise HTTPException(
                status_code=status.HTTP_401_UNAUTHORIZED,
                detail="Tài khoản của bạn đã bị khóa. Vui lòng liên hệ shop!",
                headers={"WWW-Authenticate": "Bearer"},
            )
        role = info.get("role") or role

    return {"username": username, "role": role}


def require_admin(current_user: dict = Depends(get_current_user)):
    if current_user.get("role") != "admin":
        raise HTTPException(
            status_code=status.HTTP_403_FORBIDDEN,
            detail="Chỉ Admin mới có quyền thực hiện thao tác này",
        )
    return current_user


def require_internal(x_internal_key: str = Header(default="")):
    """Chỉ cho phép service nội bộ (order-service) gọi qua header X-Internal-Key."""
    if not hmac.compare_digest(x_internal_key.encode(), INTERNAL_API_KEY.encode()):
        raise HTTPException(
            status_code=status.HTTP_403_FORBIDDEN,
            detail="Chỉ cho phép gọi nội bộ giữa các service",
        )
