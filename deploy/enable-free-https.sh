#!/usr/bin/env bash
# ==============================================================================
# CẤP CHỨNG CHỈ HTTPS MIỄN PHÍ CHO BACKEND VPS MÀ KHÔNG CẦN MUA TÊN MIỀN
# VÌ SAO BẮT BUỘC: Frontend trên Render/Vercel chạy https://, nếu gọi vào Backend
# chạy http://<IP> thì trình duyệt Chrome/Edge sẽ chặn cứng (Mixed Content Blocked).
#
# Cách chạy trên VPS:
#   bash /opt/dillustration/deploy/enable-free-https.sh email_cua_ban@gmail.com
# ==============================================================================
set -euo pipefail

EMAIL="${1:-admin@dillustration.art}"
NGINX_CONF="/etc/nginx/sites-available/dillustration.conf"
ENV_FILE="/opt/dillustration/.env"

PUBLIC_IP="$(curl -4 -fsSL https://ifconfig.me || hostname -I | awk '{print $1}')"
DASHED_IP="${PUBLIC_IP//./-}"

echo "==> [1/3] Cài đặt Certbot cho Nginx..."
export DEBIAN_FRONTEND=noninteractive
apt-get update -y
apt-get install -y certbot python3-certbot-nginx

obtain_cert() {
  local domain="$1"
  echo "==> Đang xin chứng chỉ HTTPS Let's Encrypt cho: ${domain} ..."
  cp /opt/dillustration/deploy/nginx/dillustration.conf "${NGINX_CONF}"
  sed -i "s/server_name _;/server_name ${domain};/g" "${NGINX_CONF}"
  ln -sf "${NGINX_CONF}" /etc/nginx/sites-enabled/dillustration.conf
  rm -f /etc/nginx/sites-enabled/default
  nginx -t && systemctl reload nginx

  certbot --nginx -d "${domain}" \
    --non-interactive --agree-tos --email "${EMAIL}" --redirect
}

PRIMARY_DOMAIN="api.${DASHED_IP}.sslip.io"
FALLBACK_DOMAIN="api.${DASHED_IP}.nip.io"
ACTIVE_DOMAIN=""

if obtain_cert "${PRIMARY_DOMAIN}"; then
  ACTIVE_DOMAIN="${PRIMARY_DOMAIN}"
elif obtain_cert "${FALLBACK_DOMAIN}"; then
  ACTIVE_DOMAIN="${FALLBACK_DOMAIN}"
else
  echo "ERROR: Cả sslip.io và nip.io đều đang chạm giới hạn tuần của Let's Encrypt."
  echo "Giải pháp: Tạo 1 subdomain miễn phí tại https://www.duckdns.org trỏ về ${PUBLIC_IP} rồi chạy:"
  echo "  certbot --nginx -d ten-cua-ban.duckdns.org"
  exit 1
fi

echo "==> [3/3] Cập nhật VPS_PUBLIC_URL=https://${ACTIVE_DOMAIN} trong ${ENV_FILE}..."
if [ -f "${ENV_FILE}" ]; then
  if grep -q '^VPS_PUBLIC_URL=' "${ENV_FILE}"; then
    sed -i "s|^VPS_PUBLIC_URL=.*|VPS_PUBLIC_URL=https://${ACTIVE_DOMAIN}|g" "${ENV_FILE}"
  else
    echo "VPS_PUBLIC_URL=https://${ACTIVE_DOMAIN}" >> "${ENV_FILE}"
  fi
fi

echo ""
echo "=============================================================================="
echo "ĐÃ BẬT HTTPS THÀNH CÔNG CHO BACKEND TRÊN VPS CLOUDFLY!"
echo "  - URL Backend HTTPS:      https://${ACTIVE_DOMAIN}"
echo "  - Điền vào Render FE:     NEXT_PUBLIC_API_URL=https://${ACTIVE_DOMAIN}/api/v1"
echo "  - Điền vào Render FE:     NEXT_PUBLIC_SIGNALR_URL=https://${ACTIVE_DOMAIN}"
echo "  - Kiểm tra OpenAPI:       https://${ACTIVE_DOMAIN}/openapi/v1.json"
echo "=============================================================================="
