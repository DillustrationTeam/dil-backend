# Hướng dẫn đưa Dillustration (Frontend + Backend) lên VPS CloudFly

Tài liệu này cấu hình cho trường hợp:
- Truy cập trực tiếp qua **IP Public của VPS CloudFly** (`http://<IP_VPS>`), chung cổng `80` qua **Nginx Reverse Proxy**.
- Kết nối tới **Host SQL Server có sẵn** (không tốn 2 GB RAM chạy SQL Server trên VPS).
- Giữ lưu trữ **Cloudflare R2 + Cloudinary**, kèm Docker Volume dự phòng cho `/uploads`.
- Hỗ trợ **cả 2 cách triển khai**:
  1. **Cách A (Tự động CI/CD khuyên dùng):** GitHub Actions tự build image đẩy lên `ghcr.io`, SSH vào VPS kéo về chạy (VPS chỉ cần 1–2 GB RAM là chạy rất mượt).
  2. **Cách B (Build trực tiếp trên VPS):** Clone code lên VPS và chạy `docker compose up -d --build`.

---

## Bước 1: Mở Firewall trên trang quản trị CloudFly & Host DB
1. Vào trang quản trị `my.cloudfly.vn` -> chọn Cloud Server -> tab **Firewall**:
   - Cho phép **Inbound TCP**: cổng **`22` (SSH)**, **`80` (HTTP)**, **`443` (HTTPS)**.
2. Trên **Host SQL Server có sẵn** của bạn:
   - Nếu DB đặt ở server khác có whitelist IP, hãy thêm **IP Public của VPS CloudFly** vào danh sách cho phép kết nối cổng `1433`.

---

## Bước 2: Khởi tạo VPS CloudFly (Chỉ chạy 1 lần đầu)

Từ máy Windows hiện tại, đẩy thư mục cài đặt lên VPS (thay `<IP_VPS>` bằng IP thật):

```powershell
# Chạy tại thư mục D:\SEP490_Final\Web trên PowerShell:
ssh root@<IP_VPS> "mkdir -p /opt/dillustration/deploy/nginx"
scp docker-compose.yml docker-compose.ghcr.yml .env.vps.example root@<IP_VPS>:/opt/dillustration/
scp deploy/setup-vps.sh root@<IP_VPS>:/opt/dillustration/deploy/
scp deploy/nginx/dillustration.conf root@<IP_VPS>:/opt/dillustration/deploy/nginx/
```

*(Hoặc nếu bạn đã push repo `dil-backend` lên GitHub, chỉ cần SSH vào VPS lấy bộ file từ `dil-backend/deploy/`).*

Sau đó SSH vào VPS và chạy script cài đặt tự động (tạo 4 GB Swap + Docker + Nginx + UFW + sinh sẵn `.env` với IP Public của VPS):

```bash
ssh root@<IP_VPS>
sed -i 's/\r$//' /opt/dillustration/deploy/setup-vps.sh
bash /opt/dillustration/deploy/setup-vps.sh
```

Mở file `/opt/dillustration/.env` và điền thông số thật của bạn (đặc biệt là `DB_CONNECTION_STRING` trỏ về Host SQL Server có sẵn, R2, Cloudinary, PayOS):

```bash
nano /opt/dillustration/.env
```

---

## Bước 3: Khởi chạy ứng dụng (Chọn Cách A hoặc Cách B)

### Cách A — Triển khai tự động qua GitHub Actions (CI/CD)
Trong cả **2 repo GitHub** (`DillustrationTeam/dil-backend` và `DillustrationTeam/dil-frontend`), vào **Settings -> Secrets and variables -> Actions**:

1. Tạo **SSH Key riêng cho GitHub Actions** trên VPS:
   ```bash
   ssh-keygen -t ed25519 -C "github-actions-deploy" -f ~/.ssh/gha_deploy -N ""
   cat ~/.ssh/gha_deploy.pub >> ~/.ssh/authorized_keys
   cat ~/.ssh/gha_deploy   # Copy toàn bộ nội dung private key này
   ```
2. Thêm **Repository Secrets** cho **CẢ 2 repo**:
   - `VPS_HOST`: `<IP_VPS>` (ví dụ: `103.xxx.xxx.xxx` — không có `http://`)
   - `VPS_USER`: `root`
   - `VPS_PORT`: `22`
   - `VPS_SSH_KEY`: nội dung private key `~/.ssh/gha_deploy` vừa copy
3. Riêng bên repo **`dil-frontend`**, thêm thêm Secret/Variable (nếu dùng Google Login):
   - `GOOGLE_CLIENT_ID`: Client ID Google OAuth của bạn
   - *(Tùy chọn)* Variable `VPS_PUBLIC_URL`: `http://<IP_VPS>` (mặc định workflow đã tự suy từ `http://${VPS_HOST}`)
4. Push code lên nhánh `main` (hoặc vào tab **Actions** bấm **Run workflow** ở mục `Deploy Backend to CloudFly VPS` và `Deploy Frontend to CloudFly VPS`). Hệ thống sẽ tự động build trên GitHub, đẩy image lên GHCR và khởi động container trên CloudFly!

---

### Cách B — Build và chạy trực tiếp trên VPS (Không qua GitHub Actions)
Nếu muốn tự clone và build ngay trên VPS:

```bash
cd /opt/dillustration
git clone https://github.com/DillustrationTeam/dil-backend.git
git clone https://github.com/DillustrationTeam/dil-frontend.git

docker compose --env-file .env up -d --build
docker compose logs -f
```

---

## Bước 4: Kiểm tra hoạt động & Lưu ý quan trọng khi chạy bằng IP

1. Mở trình duyệt truy cập:
   - Trang chủ Web: `http://<IP_VPS>`
   - Kiểm tra OpenAPI Backend: `http://<IP_VPS>/openapi/v1.json`
2. **Lưu ý về PayOS Webhook:**
   - Vào Dashboard PayOS, đổi Webhook URL sang `http://<IP_VPS>/api/v1/...` (theo đúng route webhook hiện tại của bạn).
3. **Lưu ý về Google Sign-In khi chưa có tên miền:**
   - Google Cloud Console **không cho phép** thêm địa chỉ IP trần (`http://103.x.x.x`) vào *Authorized JavaScript origins* (đăng nhập bằng Email/Mật khẩu vẫn hoạt động 100%).
   - **Mẹo miễn phí nếu cần test Google Sign-In ngay khi chưa mua domain:** Đổi `VPS_PUBLIC_URL` thành `http://<IP_VPS>.nip.io` (dịch vụ wildcard DNS miễn phí trỏ thẳng về IP của bạn), sau đó thêm `http://<IP_VPS>.nip.io` vào Google Cloud Console!
4. **Khi nào mua tên miền & muốn bật HTTPS miễn phí:**
   - Trỏ bản ghi DNS `A` về `<IP_VPS>`, đổi `server_name _;` trong `/etc/nginx/sites-available/dillustration.conf` thành `server_name tenmien.vn;`, chạy:
     ```bash
     apt install -y certbot python3-certbot-nginx
     certbot --nginx -d tenmien.vn
     ```
   - Đổi `VPS_PUBLIC_URL=https://tenmien.vn` trong `/opt/dillustration/.env` (và Variable trên GitHub `dil-frontend`) rồi build lại Frontend là xong!
