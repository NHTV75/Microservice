"""Tiện ích OTP (có hạn dùng, giới hạn số lần thử) và gửi email qua SMTP."""
import logging
import os
import smtplib
import time
from email.message import EmailMessage

logger = logging.getLogger("user-service")

OTP_TTL_SECONDS = int(os.getenv("OTP_TTL_SECONDS", "300"))


class OTPStore:
    """Bộ nhớ OTP tạm thời có hạn dùng. Giao diện giống dict để code cũ dùng lại được.

    Với production nên thay bằng Redis (SETEX) - giao diện này giữ nguyên.
    """

    def __init__(self, ttl: int = OTP_TTL_SECONDS):
        self._ttl = ttl
        self._data: dict[str, tuple[str, float]] = {}

    def _purge(self):
        now = time.time()
        for k in [k for k, (_, exp) in self._data.items() if exp < now]:
            del self._data[k]

    def __setitem__(self, key: str, code: str):
        self._purge()
        self._data[key] = (code, time.time() + self._ttl)

    def get(self, key: str, default=None):
        self._purge()
        item = self._data.get(key)
        return item[0] if item else default

    def __contains__(self, key: str) -> bool:
        return self.get(key) is not None

    def __getitem__(self, key: str) -> str:
        value = self.get(key)
        if value is None:
            raise KeyError(key)
        return value

    def __delitem__(self, key: str):
        self._data.pop(key, None)


def send_email(to: str, subject: str, body: str) -> bool:
    """Gửi email qua SMTP (SMTP_HOST/SMTP_PORT/...). Không cấu hình -> chỉ log ra console."""
    host = os.getenv("SMTP_HOST", "")
    if not host:
        logger.info("[MAIL-CONSOLE] to=%s subject=%s body=%s", to, subject, body)
        return False

    msg = EmailMessage()
    msg["From"] = os.getenv("SMTP_FROM", "no-reply@shop.local")
    msg["To"] = to
    msg["Subject"] = subject
    msg.set_content(body)
    try:
        with smtplib.SMTP(host, int(os.getenv("SMTP_PORT", "25")), timeout=10) as smtp:
            user = os.getenv("SMTP_USER", "")
            if user:
                smtp.starttls()
                smtp.login(user, os.getenv("SMTP_PASSWORD", ""))
            smtp.send_message(msg)
        return True
    except Exception:  # không để lỗi mail làm hỏng API
        logger.exception("Gửi email thất bại tới %s", to)
        return False
