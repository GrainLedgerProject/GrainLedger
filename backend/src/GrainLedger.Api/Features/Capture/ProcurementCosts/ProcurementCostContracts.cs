using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace GrainLedger.Api.Features.Capture;

public sealed record ProcurementCostInput(Guid EntityId, string? Category, Guid? ProcurementItemId,
    string? Currency, string? UnitPricePerKg, string? Amount, DateOnly OccurredOn,
    string? Description = null, string? EvidenceRef = null);
public sealed record ProcurementCostRevisionInput(int ExpectedVersion, string? Currency,
    string? UnitPricePerKg, string? Amount, DateOnly OccurredOn, string? Description = null,
    string? EvidenceRef = null, string? Reason = null);
public sealed record ProcurementCostVoidInput(int ExpectedVersion, string? Reason);
public sealed record CreateProcurementCostRequest(string? DeviceId, Guid ClientOperationId,
    DateTimeOffset CapturedAt, int PayloadSchemaVersion, ProcurementCostInput? Payload);
public sealed record ReviseProcurementCostRequest(string? DeviceId, Guid ClientOperationId,
    DateTimeOffset CapturedAt, int PayloadSchemaVersion, ProcurementCostRevisionInput? Payload);
public sealed record VoidProcurementCostRequest(string? DeviceId, Guid ClientOperationId,
    DateTimeOffset CapturedAt, int PayloadSchemaVersion, ProcurementCostVoidInput? Payload);
public sealed record ProcurementCostResponse(Guid Id, Guid ProcurementId, Guid? ProcurementItemId,
    string Category, string Status, int Version, string Action, string Currency,
    string? QuantityBasisKg, string? UnitPricePerKg, string Amount, DateOnly OccurredOn,
    string? Description, string? EvidenceRef, string? Reason, Guid RecordedBy, DateTimeOffset RecordedAt);
public sealed record ProcurementCostsResponse(Guid ProcurementId, string Currency,
    IReadOnlyList<ProcurementCostResponse> Items, int Page, int PageSize, int TotalCount, bool HasMore,
    string PurchaseTotal, string AdditionalTotal, string RecordedTotal,
    int PurchaseLineCount, int TotalLineCount, string Completeness);
public sealed record ProcurementCostHistoryResponse(Guid Id, IReadOnlyList<ProcurementCostResponse> Items,
    int Page, int PageSize, int TotalCount, bool HasMore);

internal static partial class ProcurementCostValues
{
    internal const decimal MaxAmount = 99999999999999999999m;
    internal const decimal MaxPrice = 99999999999999.999999m;
    [GeneratedRegex("^[0-9]+(?:\\.[0-9]{1,6})?$", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalPattern();
    internal static string Number(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture);
    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static bool TryPrice(string? input, out decimal value) => TryDecimal(input, MaxPrice, out value);
    internal static bool TryAmount(string? input, out decimal value) => TryDecimal(input, MaxAmount, out value) && value > 0 && decimal.Truncate(value) == value;
    private static bool TryDecimal(string? input, decimal max, out decimal value)
    {
        value = 0;
        return input is not null && input.Length <= 28 && DecimalPattern().IsMatch(input) &&
            decimal.TryParse(input, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) && value <= max;
    }
    internal static bool TryPurchaseAmount(decimal quantity, decimal price, out decimal amount)
    {
        amount = 0;
        // Multiplying two numeric(20,6) values can require 40 significant digits.
        // Decimal multiplication may round a value immediately below .5 up to .5
        // before the VND rounding step. Work in exact millionths instead.
        if (quantity <= 0 || quantity > MaxPrice || price < 0 || price > MaxPrice ||
            decimal.Round(quantity, 6) != quantity || decimal.Round(price, 6) != price) return false;
        var quantityUnits = new BigInteger(quantity * 1_000_000m);
        var priceUnits = new BigInteger(price * 1_000_000m);
        var whole = BigInteger.DivRem(quantityUnits * priceUnits, 1_000_000_000_000L, out var remainder);
        if (remainder >= 500_000_000_000L) whole++;
        if (whole > new BigInteger(MaxAmount)) return false;
        amount = (decimal)whole;
        return true;
    }
}
