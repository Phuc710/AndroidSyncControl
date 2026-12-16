# 02 — Tracking, Analytics & Log Collector APIs

## 1. User Behavior Tracking (UBT / UBTA)
- `POST https://ubt.tracking.shopee.vn/v4/event_batch`
- `POST https://ubta.tracking.shopee.vn/v4/event_batch`
- `POST https://ubt.tracking.shopee.vn/v4/tss/affiliate/event_batch`
- `POST https://ubt.tracking.shopee.vn/v4/tss/install/event_batch`
- `POST https://ubta.tracking.shopee.vn/v4/tss/install/event_batch`
- **Đặc điểm:** Gửi theo batch (nén gzip), mang theo `af-ac-enc-sz-token`, `x-shopee-client-timezone`, `user-agent`.

## 2. Application Performance Monitoring (APM)
- `POST https://apm.tracking.shopee.vn/v4/event_batch`
  - **Headers đáng chú ý:** Mang trực tiếp `x-spc-df: 8f9705dbea41012e`, `shopee_http_dns_mode: 1`, `x-csrftoken`, `cookie`, `af-ac-enc-sz-token`.
  - **Body:** Dữ liệu nén gzip.
- `GET https://live-apm.shopee.vn/apmapi/v1/timestamp`
- `GET https://live.shopee.vn/dataapi/dataweb/timestamp/calibration`
  - Hiệu chuẩn đồng hồ client-server để tính timestamp cho chữ ký và event.

## 3. Log Collector & Patronus Log Receiver
- `GET https://log-collector.shopee.vn/app/get_log_config_list?nonstr=8i3BIKk32tNFCsK3DOeG&user_id=0&signature=e8e01568341bc28a`
  - Dùng `nonstr` + `signature` để lấy cấu hình ghi log từ xa.
- `POST https://patronus.idata.shopeemobile.com/log-receiver/api/v1/0/vn/event/batch`
  - Kênh đẩy log batch thứ 2 của Patronus song song với `/event-receiver/api/v4/vn`.

