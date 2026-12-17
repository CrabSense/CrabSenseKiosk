# Dữ liệu controller trong HDF5

Kiosk giữ mẫu trong SQLite, đóng file HDF5 cục bộ và gửi lô mẫu JSON nén gzip khi kết nối được BE. BE tạo lại file HDF5, đối chiếu SHA-256 rồi lưu vào MinIO. Kiosk chỉ bỏ mẫu khỏi hàng đợi khi biên nhận khớp ID file và SHA-256.

## Cấu trúc file

Dataset `/schema_version` có kiểu `Int32`. File phiên bản 1 chứa các trường số và định danh. Khi có chi tiết văn bản, file dùng phiên bản 2 và thêm `/measurements/detail`. File phiên bản 1 tiếp tục mở được. Mỗi dòng trong các dataset tương ứng với cùng một mẫu.

| Trường trong `/measurements` | Kiểu | Ý nghĩa |
| --- | --- | --- |
| `time_unix_ms` | Int64 | Mốc thời gian UTC, tính bằng mili giây Unix. Telemetry ESP dùng giờ Kiosk nhận. |
| `source` | UTF-8 | Nguồn dữ liệu. |
| `device_code` | UTF-8 | Mã thiết bị, mã trạm WaterBench hoặc mã mạch gửi chẩn đoán. |
| `sensor_code` | UTF-8 | Mã trường đo hoặc sự kiện. |
| `value` | Float64 | Số đo hoặc trạng thái. Dòng có đơn vị `text` dùng giá trị kỹ thuật 1. |
| `unit` | UTF-8 | Đơn vị đo hoặc kiểu giá trị như `state`, `event`, `text`. |
| `pin` | Int32 | Chân hoặc kênh thiết bị. Giá trị -1 nghĩa là mẫu không gắn với chân cụ thể. |
| `event_id` | UTF-8 | ID tương quan. Các dòng cùng một quan sát RailCam hoặc chẩn đoán WaterBench dùng chung ID. |
| `detail` | UTF-8 | Chi tiết văn bản, có từ phiên bản 2. Dòng không có chi tiết để trống. |

Các trường UTF-8 được lưu bằng mảng `UInt8` hai chiều, đệm byte 0 và giới hạn 256 byte mỗi dòng.

## Dữ liệu theo nguồn

| Nguồn | Trường được lưu |
| --- | --- |
| `sensor`, `edge-v2`, `ups` | Giá trị, đơn vị, mã đo và chân khi Kiosk có các thông tin đó. Với payload ESP thiếu mã trường, dùng `float_<pin>`. |
| `rail` | Kết nối kèm trạng thái do mạch trả về, đã home, đang chạy, chế độ tay, camera, cờ lỗi kèm nội dung lỗi. Vị trí X/Z theo mm được lưu sau khi home. Lưu trạng thái động cơ `m1`, `m2`, `m3` khi RailCam gửi và các sự kiện lỗi công việc đã được Kiosk ghi nhận. Lưu ID và kết quả lệnh khi báo cáo lệnh thay đổi. |
| `relay` | Kênh relay và trạng thái mới 0 hoặc 1 khi đổi bật/tắt. Quan sát đầu tiên tạo mốc so sánh. |
| `waterbench` | pH và nhiệt độ từ hồ sơ đo NH3 khi có số đo hợp lệ. |
| `waterbench-diagnostic` | Điện áp chân pH/TDS (mV), RTD thô và mã lỗi RTD khi có giá trị. Cờ hiệu chuẩn (0/1) và tuổi mẫu (ms) đi kèm. ID chứa trạm, mạch, mã lượt khởi động và số thứ tự mẫu. |

Bật nguồn cảm biến trong cấu hình HDF5 để ghi RailCam và relay. Bật nguồn WaterBench để ghi số đo hồ sơ NH3 và chẩn đoán. Triển khai BE hỗ trợ phiên bản 2 trước khi cập nhật Kiosk để các lô có chi tiết văn bản được xác nhận. Tab **Cấu trúc HDF5** hiển thị dataset thực có trong file. Bảng có thể lọc theo **Chi tiết thiết bị** với file phiên bản 2.
