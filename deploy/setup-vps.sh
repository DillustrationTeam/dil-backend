#!/usr/bin/env bash
# ==============================================================================
# DILLUSTRATION — SCRIPT KHỞI TẠO VPS UBUNTU 22.04 / 24.04 TRÊN CLOUDFLY
# Chạy với quyền root:
#   sudo bash setup-vps.sh
# ==============================================================================
set -euo pipefail

APP_DIR="/opt/dillustration"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

echo "==> [1/5] Kiểm tra và tạo 4GB Swap (tránh hết RAM khi build Docker)..."
if ! swapon --show | grep -q '/swapfile'; then
  fallocate -l 4G /swapfile || dd if=/dev/zero of=/swapfile bs=1M count=4096
  chmod 600 /swapfile
  mkswap /swapfile
  swapon /swapfile
  grep -q '/swapfile' /etc/fstab || echo '/swapfile none swap sw 0 0' >> /etc/fstab
  echo "    Đã tạo và bật 4GB Swap."
else
  echo "    Swap đã tồn tại, bỏ qua."
fi

echo "==> [2/5] Cập nhật gói hệ thống và cài đặt Docker, Git, Nginx, UFW..."
export DEBIAN_FRONTEND=noninteractive
apt-get update -y
apt-get install -y ca-certificates curl gnupg git nginx ufw

if ! command -v docker >/dev/null 2>&1; then
  curl -fsSL https://get.docker.com | sh
fi
systemctl enable --now docker
systemctl enable --now nginx

echo "==> [3/5] Mở tường lửa UFW trên Ubuntu (22, 80, 443)..."
ufw allow OpenSSH
ufw allow 'Nginx Full'
ufw --force enable

echo "==> [4/5] Chuẩn bị thư mục ứng dụng tại ${APP_DIR}..."
mkdir -p "${APP_DIR}"

# Tự động chép các file compose và .env mẫu vào /opt/dillustration nếu chạy từ thư mục deploy
for f in docker-compose.yml docker-compose.ghcr.yml .env.vps.example; do
  if [ -f "${SCRIPT_DIR}/../${f}" ] && [ ! -f "${APP_DIR}/${f}" ]; then
    cp "${SCRIPT_DIR}/../${f}" "${APP_DIR}/${f}"
  elif [ -f "${SCRIPT_DIR}/${f}" ] && [ ! -f "${APP_DIR}/${f}" ]; then
    cp "${SCRIPT_DIR}/${f}" "${APP_DIR}/${f}"
  fi
done

if [ ! -f "${APP_DIR}/.env" ] && [ -f "${APP_DIR}/.env.vps.example" ]; then
  PUBLIC_IP="$(curl -4 -fsSL https://ifconfig.me || hostname -I | awk '{print $1}')"
  RANDOM_JWT="$( head -c 48 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 48 )"
  cp "${APP_DIR}/.env.vps.example" "${APP_DIR}/.env"
  sed -i "s|http://REPLACE_WITH_CLOUDFLY_VPS_IP|http://${PUBLIC_IP}|g" "${APP_DIR}/.env"
  sed -i "s|REPLACE_WITH_MIN_32_CHAR_STRONG_RANDOM_SECRET_KEY_2026!|${RANDOM_JWT}|g" "${APP_DIR}/.env"
  chmod 600 "${APP_DIR}/.env"
  echo "    Đã sinh sẵn ${APP_DIR}/.env với IP Public: http://${PUBLIC_IP} và JWT_SECRET_KEY ngẫu nhiên!"
fi

echo "==> [5/5] Cài đặt cấu hình Nginx Reverse Proxy..."
if [ -f "${SCRIPT_DIR}/nginx/dillustration.conf" ]; then
  cp "${SCRIPT_DIR}/nginx/dillustration.conf" /etc/nginx/sites-available/dillustration.conf
  ln -sf /etc/nginx/sites-available/dillustration.conf /etc/nginx/sites-enabled/dillustration.conf
  rm -f /etc/nginx/sites-enabled/default
  nginx -t
  systemctl reload nginx
  echo "    Nginx đã sẵn sàng lắng nghe cổng 80!"
fi

echo ""
echo "=============================================================================="
echo "HOÀN TẤT CÀI ĐẶT NỀN TẢNG VPS CLOUDFLY!"
echo "Bước tiếp theo:"
echo "  1. Mở file cấu hình:  nano ${APP_DIR}/.env"
echo "     (Điền DB_CONNECTION_STRING của Host DB, R2, Cloudinary, PayOS...)"
echo "  2. Nhớ mở cổng 22, 80, 443 trong mục Firewall trên web my.cloudfly.vn"
echo "  3. Khởi chạy ứng dụng theo 1 trong 2 cách trong README-CLOUDFLY.md"
echo "=============================================================================="
