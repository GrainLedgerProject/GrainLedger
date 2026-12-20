using System.Text.Json;

namespace GrainLedger.Api.Configuration;

internal static class JsonDefaults
{
    internal static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}
