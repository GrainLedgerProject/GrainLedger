# Bàn giao FE: ngày thu hoạch trên PRC và bổ sung lượng thuốc đã quên

File này gồm **hai việc**: (1) ngày thu hoạch thực tế trên phiếu thu mua và (2) bổ sung lượng thuốc cho khai báo Farmer đã ghi nhận nhưng bỏ trống lượng.

## 1. Ngày thu hoạch thực tế trên phiếu thu mua

**Trang:** `/field/receipts/new` — form **Lập Phiếu & Tạo Lô Nguồn**, từng dòng thửa–vụ.

### Vấn đề hiện tại

FE điền ngày Farmer đã khai vào ô **Ngày thu hoạch thực tế** rồi khóa ô này. FE còn báo “Phiếu phải dùng ngày này” và từ chối lập phiếu nếu hai ngày khác nhau. Nút **Kiểm tra điều kiện thu mua** chỉ gửi `plotSeasonId`, nên không kiểm tra được theo ngày Purchasing xác nhận tại lúc nhận lúa. BE đã hỗ trợ trường hợp hai ngày khác nhau.

### Cần sửa

1. **Ngày thu hoạch:** Vẫn điền sẵn ngày Farmer đã khai, nhưng cho Purchasing chỉnh. Hiển thị ngày Farmer khai bên cạnh để đối chiếu; không tự sửa lịch của Farmer. Bỏ thông báo “Phiếu phải dùng ngày này” và kiểm tra FE bắt hai ngày trùng nhau. Vẫn chặn ngày thu hoạch sau ngày cân thu mua.
2. **Nếu Purchasing chọn ngày khác:** Chỉ hiện thêm **một ô bắt buộc**: “Xác nhận ngày thu hoạch thực tế khác ngày Farmer khai”. Nội dung là ghi chú ngắn, chẳng hạn “Farmer xác nhận thu hoạch thực tế ngày 29/12 khi giao lúa”. Không thêm ô bằng chứng riêng; `evidenceRef` không bắt buộc cho trường hợp này.
3. **Nút “Kiểm tra điều kiện thu mua”:** Gửi `POST /api/preharvest/quick-check` với `plotSeasonId` và `harvestOn` là ngày đang ở trên dòng phiếu. Khi ngày khác ngày Farmer khai, gửi thêm `reason` từ ô xác nhận. BE tự lấy thị trường mục tiêu, lịch, khai báo thuốc và quy tắc đã lưu; không thêm form nhập lại các dữ liệu đó.
4. **Kết quả:** Hiện trạng thái và `findings` BE trả về. Chỉ gắn `preharvestReviewId` vào dòng phiếu khi kết quả là `ELIGIBLE_FOR_SAMPLING`, có `id` và `harvestOn` **đúng ngày đang chọn**. Khi đổi ngày, xóa review đã chọn và yêu cầu bấm kiểm tra lại. `REVIEW_REQUIRED` và `INELIGIBLE` chỉ hiển thị lý do, không gắn review đủ điều kiện.
5. **Lưu phiếu:** Gửi `harvestedOn` là ngày Purchasing xác nhận cùng `preharvestReviewId` hợp lệ trên dòng PRC. BE sẽ kiểm tra lại; nếu Farmer đổi ngày khai hoặc dữ liệu phun thuốc thay đổi sau screening, FE báo kết quả cũ hết hiệu lực và cho kiểm tra lại. Với phiếu lưu offline, không coi kiểm tra cục bộ là kết quả đủ điều kiện; xử lý phản hồi BE khi đồng bộ.

### Ví dụ cần chạy được

Farmer khai thu hoạch **28/12/2026**. Khi nhận lúa, Purchasing xác nhận thực tế **29/12/2026**, ghi một câu xác nhận, bấm **Kiểm tra điều kiện thu mua**. FE gửi:

```json
{
  "plotSeasonId": "<ID thửa–vụ>",
  "harvestOn": "2026-12-29",
  "reason": "Farmer xác nhận thu hoạch thực tế ngày 29/12 khi giao lúa"
}
```

Nếu BE trả `ELIGIBLE_FOR_SAMPLING` cho **29/12**, FE gắn `id` của review vào dòng PRC và gửi `harvestedOn: "2026-12-29"` khi lập phiếu. Ngày **28/12** Farmer đã khai vẫn được giữ trong lịch. Nếu BE trả kết quả khác, hiện lý do và không gắn review đủ điều kiện.

### Vị trí code FE hiện tại

- `src/features/field/components/ProcurementLineScreening.tsx`: bỏ `readOnly` của ô ngày, đổi thông báo và gửi ngày/ghi chú khi quick check; chỉ chọn review khớp ngày.
- `src/features/field/model/procurementHarvest.ts`: bỏ kiểm tra bắt ngày PRC trùng ngày Farmer khai; giữ kiểm tra ngày sau thời điểm cân và kiểm tra review cần thiết.
- `src/api/captureExtended.ts`: mở kiểu request `quickCheck` cho `harvestOn?: string`, `reason?: string` (`evidenceRef?: string` là tùy chọn của BE, không cần ô nhập trên form này).
- `src/features/field/pages/ProcurementReceiptPage.tsx`: lưu ghi chú khác ngày theo từng dòng, xóa `preharvestReviewId` khi ngày đổi, gửi `harvestedOn` và review đúng ngày.

**Kiểm thử FE:** ngày trùng Farmer khai; ngày khác và có ghi chú; đổi ngày sau khi đã sàng lọc; kết quả `REVIEW_REQUIRED`/`INELIGIBLE`; Farmer sửa lịch sau khi đã sàng lọc; phiếu offline được BE kiểm tra khi đồng bộ.

## 2. Bổ sung lượng thuốc đã quên nhập

**Trang:** `/farmer/spray-submissions` — bảng **Lịch sử khai báo của tôi**.

**Vấn đề hiện tại:** Bảng đã hiển thị “chưa ghi lượng” khi một sản phẩm thiếu lượng phun, nhưng khai báo ở trạng thái `RECORDED` không có nút để Farmer bổ sung.

**Cần sửa FE:**

1. Trên dòng khai báo `RECORDED`, chỉ hiện nút **“Bổ sung lượng phun”** nếu ít nhất một sản phẩm trong `payload.items` chưa có cả `appliedAmount` và `appliedUnit`. Không hiện nút này cho khai báo không phun thuốc hoặc sản phẩm đã có lượng.
2. Khi bấm, cho Farmer chọn sản phẩm còn thiếu (nếu có nhiều sản phẩm), nhập **lượng sản phẩm đã phun** và **đơn vị** `L`, `ML`, `KG` hoặc `G`. Giữ nguyên ngày phun, thửa–vụ, diện tích, tên sản phẩm và hoạt chất. Không thêm trường lý do hoặc bằng chứng. Kiểm tra lượng là số dương và chọn đơn vị hợp lệ; **không chặn chỉ vì đơn vị lượng và đơn vị nồng độ nhãn khác hệ**, ví dụ `L` với `g/kg`.
3. Gọi `POST /api/farmer/me/spray-records/{submissionId}/amount-correction` bằng envelope `FarmerCommand` hiện có. `itemIndex` là vị trí sản phẩm trong `payload.items`, bắt đầu từ **0**. `expectedVersion` lấy từ `submission.version`; mỗi lần bấm lưu mới tạo `clientOperationId` mới.

```json
{
  "deviceId": "web-portal",
  "clientOperationId": "<UUID mới>",
  "capturedAt": "<ISO timestamp>",
  "expectedVersion": 1,
  "payload": {
    "itemIndex": 0,
    "appliedAmount": "0.5",
    "appliedUnit": "L"
  }
}
```

4. Khi lưu thành công, tải lại lịch sử khai báo và lịch mùa vụ để hiện lượng mới. Kết quả sàng lọc thu mua cũ có thể hết hiệu lực do dữ liệu phun đã đổi; yêu cầu kiểm tra lại trước khi dùng cho PRC.
5. Nếu BE trả `SPRAY_AMOUNT_ALREADY_RECORDED`, báo lượng đã được bổ sung và tải lại dữ liệu. Nếu trả `FARMER_RECORD_STALE`, báo bản ghi đã thay đổi và tải lại trước khi thử tiếp. API này **chỉ bổ sung một lần cho sản phẩm còn trống lượng**, không phải chức năng sửa lượng đã ghi.

**Vị trí code FE hiện tại:** `src/features/farmer/pages/FarmerSpraySubmissionsPage.tsx` (nút ở bảng lịch sử), `src/api/farmerAccess.ts` (thêm method và kiểu payload). Tái sử dụng `createFarmerCommand()` và `FarmerSpraySubmissionDto.version` hiện có.

**Kiểm thử FE:** một sản phẩm thiếu lượng; nhiều sản phẩm nhưng chỉ một sản phẩm thiếu lượng; sản phẩm đã có lượng; lỗi version cũ; lưu thành công rồi lịch và bảng lịch sử hiện lượng mới.
