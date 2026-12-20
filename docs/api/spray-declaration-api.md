# F05: API khai báo phun thuốc

Nhân viên thu mua ghi một lần phun trên một thửa–vụ. Một khai báo có một hoặc nhiều dòng. Tên thuốc hoặc hoạt chất là thông tin được khai báo, không phải kết quả xét nghiệm và không chứng minh đạt MRL.

## API và quyền

| API | Quyền | Kết quả |
| --- | --- | --- |
| `POST /api/spray-declarations` | `farms.write`, customer company | Tạo khai báo và các dòng. Trả 201 cùng `Location`. |
| `GET /api/spray-declarations?plotSeasonId={id}&page=1&pageSize=20` | `farms.read` hoặc `farms.write` | Lịch sử trong company, có `itemCount`, `hasMore`. |
| `GET /api/spray-declarations/{id}` | `farms.read` hoặc `farms.write` | Header, các dòng, nguồn thông tin và thời gian ghi. |

Các GET chỉ trả dữ liệu của company hiện hành. ID khác company trả 404 ở GET chi tiết hoặc danh sách rỗng khi lọc. `PurchasingStaff` có thể ghi. `CustomerManager` có thể đọc.

## Chuẩn bị để thử trên Scalar

1. Đăng nhập bằng tài khoản `PurchasingStaff` và nhập access token ở mục Bearer của Scalar.
2. Lấy một `plotSeasonId` từ `GET /api/plot-seasons`.
3. Nếu ghi hoạt chất, lấy `substanceId` từ `GET /api/active-substances`.

Ví dụ request. Thay các UUID và thời gian bằng dữ liệu test thật.

```json
{
  "deviceId": "web-test-01",
  "clientOperationId": "03872ee2-c9fc-4852-95da-8cbd3b72ab90",
  "capturedAt": "2026-10-13T08:00:00Z",
  "payloadSchemaVersion": 2,
  "payload": {
    "entityId": "29c1b962-d283-4ae2-9ad8-efec6aee7146",
    "plotSeasonId": "6178312b-7c52-43e1-972d-944e4e5c31d1",
    "appliedOn": "2026-10-12",
    "informationSource": "Nông dân cung cấp thông tin từ sổ ghi chép",
    "evidenceRef": null,
    "treatedAreaHa": "0.8",
    "items": [
      {
        "productName": "Sản phẩm thử nghiệm A",
        "substanceId": "11111111-1111-4111-8111-111111111111",
        "appliedAmount": "0.5",
        "appliedUnit": "L",
        "labelConcentration": "250",
        "labelConcentrationUnit": "G/L"
      }
    ]
  }
}
```

`entityId`, `clientOperationId`, `deviceId` và `capturedAt` do ứng dụng tạo. Nhân viên chọn thửa–vụ và nhập ngày phun (`appliedOn`, `YYYY-MM-DD`), nguồn thông tin, tên thuốc hoặc hoạt chất. `informationSource` bắt buộc. Mỗi dòng cần `productName` hoặc `substanceId`. Ngày phun không được sau ngày `capturedAt` theo giờ Việt Nam. Một khai báo là một lần phun; số lần phun được đếm từ các khai báo của thửa–vụ.

Form mới yêu cầu diện tích đã phun `treatedAreaHa` (ha), và mỗi sản phẩm có lượng thực dùng `appliedAmount` cùng `appliedUnit` (`L`, `ML`, `KG`, `G`). Hàm lượng hoạt chất trên nhãn là cặp tùy chọn `labelConcentration` và `labelConcentrationUnit` (`G/L`, `G/KG`, `MG/L`, `MG/KG`, `%`); nếu ghi hàm lượng thì phải chọn đúng `substanceId`. Các số gửi dưới dạng chuỗi thập phân dương, không dùng dấu phẩy. API giữ các trường mới là tùy chọn để đọc/nhận khai báo cũ; nếu gửi lượng thực dùng thì diện tích là bắt buộc. Không có ngày thu hoạch dự kiến hoặc thời gian cách ly trong khai báo này. Đây là dữ liệu canh tác, không phải nồng độ dư lượng đo được hay kết luận đạt MRL.

Với thuốc thương phẩm có nhiều hoạt chất, gửi **một** dòng `items` chứa tên và lượng sản phẩm một lần, đặt `substanceId`, `labelConcentration`, `labelConcentrationUnit` ở dòng sản phẩm thành `null`, rồi gửi `ingredients` gồm 1–20 hoạt chất khác nhau. Ví dụ `{"productName":"Mixed product","substanceId":null,"appliedAmount":"0.6","appliedUnit":"L","ingredients":[{"substanceId":"11111111-1111-4111-8111-111111111111","labelConcentration":"200","labelConcentrationUnit":"G/L"},{"substanceId":"22222222-2222-4222-8222-222222222222","labelConcentration":"125","labelConcentrationUnit":"G/L"}]}`. Một sản phẩm hỗn hợp là một lần dùng **0.6 L**, không phải hai lần dùng 0.6 L. API cũ với một `substanceId` trên dòng sản phẩm vẫn được hỗ trợ; GET chi tiết trả thêm `ingredients` cho dòng mới. Sàng lọc trước thu mua kiểm tra từng hoạt chất theo quy tắc tương ứng nhưng dùng cùng lượng sản phẩm một lần.

API vẫn dùng `payloadSchemaVersion: 2`; request chứa các trường cũ `rate` hoặc `rateUnit` bị từ chối vì chúng không xác định rõ lượng thực dùng. Gửi lại request cũ với cùng operation ID giữ nguyên kết quả cũ.

Gửi lại **nguyên request** với cùng `clientOperationId` sau khi mất response sẽ trả 200 và ID dòng cũ. Cùng operation ID nhưng đổi nội dung trả 409 `OPERATION_CONFLICT`. Tạo khai báo mới phải dùng `entityId` và `clientOperationId` mới.

GET danh sách mặc định page 1, pageSize 20, tối đa 100. Sắp xếp theo ngày phun mới nhất. GET chi tiết trả thêm `informationSource`, `capturedAt` và `items` có ID từng dòng. Query rỗng/sai trả 400. ID không thuộc company trả 404. API không có sửa hoặc xóa khai báo.

## Database và kiểm thử

Migration Capture `20261013124259_AddCaptureSprayDeclarations` tạo bảng khai báo và dòng thuốc cùng các FK. Migration `20261013134831_ChangeSprayApplicationToDate` đổi `applied_at` thành `applied_on` kiểu `date`. Migration `20261014040711_StopCollectingSprayRate` cho phép `rate` và `rate_unit` là NULL, không xóa giá trị lịch sử. Migration `20261215010000_SprayApplicationDetails` thêm diện tích, lượng thực dùng và hàm lượng nhãn bằng cột nullable; `20261215020000_SprayApplicationDetailConstraints` siết ràng buộc các cặp số và đơn vị. Không migration nào sửa dữ liệu cũ. Nguồn thông tin nằm trong event `SPRAY_DECLARATION_RECORDED`.

Migration `20261218092554_CaptureSprayItemIngredients` thêm bảng con `capture_spray_item_ingredients`; mỗi dòng liên kết một hoạt chất với một dòng sản phẩm. Migration này không thay đổi dữ liệu khai báo cũ và phải được áp dụng trước khi chạy backend dùng cấu trúc mới.

Khi tạo database mới, chạy migration theo thứ tự Identity → Catalogs → Capture. Lệnh `--migrate` và `ApiFactory` đã dùng thứ tự này. Migration bỏ liều lượng đã áp dụng lên Supabase dev ngày 14/10/2026 bằng transaction chỉ gồm thay đổi F05, vì migration thu mua P3 đứng trước nó vẫn pending trên database chung. Lịch sử EF đã ghi nhận F05; P3 vẫn pending và không được áp dụng trong bước này. API đang chạy cần restart sau khi triển khai phiên bản mới.

Kiểm thử tự động dùng PostgreSQL Testcontainers. Không ghi fixture vào Supabase dev:

```powershell
dotnet test backend/tests/GrainLedger.Api.IntegrationTests/GrainLedger.Api.IntegrationTests.csproj -c Release --filter FullyQualifiedName~SprayDeclarationTests
```
