using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace MiTaller.Services
{
    /// <summary>Credentials live only in server config (MercadoPago__AccessToken / __WebhookSecret), never in code.</summary>
    public class MercadoPagoSettings
    {
        public string AccessToken { get; set; } = string.Empty;
        public string WebhookSecret { get; set; } = string.Empty;
        public string ApiBaseUrl { get; set; } = "https://api.mercadopago.com";
        // Where the shop lands after paying; the platform reads ?pago={id} and confirms it.
        public string ReturnUrl { get; set; } = "https://plataforma.mitaller.io/suscripcion";
    }

    public record MpOrder(
        string Id,
        string Status,
        string? StatusDetail,
        string? ExternalReference,
        decimal TotalPaidAmount,
        string? PaymentId,
        string? PaymentMethodType);

    public record MpPreapproval(string Id, string Status, string? ExternalReference, decimal Amount);

    public record MpAuthorizedPayment(
        string Id, string? PreapprovalId, string Status, decimal Amount, string? PaymentId, string? PaymentStatus);

    public record MpPayment(string Id, string Status);

    /// <summary>Checkout Pro through the Orders API: card data stays on Mercado Pago's pages.</summary>
    public class MercadoPagoClient
    {
        private readonly HttpClient _http;
        private readonly MercadoPagoSettings _settings;
        private readonly ILogger<MercadoPagoClient> _logger;

        public MercadoPagoClient(HttpClient http, IOptions<MercadoPagoSettings> settings, ILogger<MercadoPagoClient> logger)
        {
            _http = http;
            _settings = settings.Value;
            _logger = logger;
            _http.BaseAddress = new Uri(_settings.ApiBaseUrl.TrimEnd('/') + "/");
            _http.Timeout = TimeSpan.FromSeconds(20);
        }

        public bool IsConfigured => !string.IsNullOrWhiteSpace(_settings.AccessToken);

        public string ReturnUrl => _settings.ReturnUrl;

        private HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.AccessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

        /// <summary>Returns the order id and the checkout_url to send the buyer to, or null on failure.</summary>
        public async Task<(string OrderId, string CheckoutUrl)?> CreateOrderAsync(
            string externalReference, string title, decimal total, string? payerEmail, string returnUrl)
        {
            var body = new Dictionary<string, object?>
            {
                ["type"] = "online",
                ["processing_mode"] = "manual",
                ["total_amount"] = Money(total),
                ["external_reference"] = externalReference,
                ["description"] = title,
                ["items"] = new[] { new { title, unit_price = Money(total), quantity = 1 } },
                ["config"] = new
                {
                    online = new
                    {
                        success_url = returnUrl,
                        failure_url = returnUrl,
                        pending_url = returnUrl,
                        auto_return = "all",
                    },
                },
            };
            if (!string.IsNullOrWhiteSpace(payerEmail)) body["payer"] = new { email = payerEmail };

            using var request = Request(HttpMethod.Post, "v1/orders");
            request.Headers.Add("X-Idempotency-Key", Guid.NewGuid().ToString());
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Mercado Pago create order failed {Status}: {Body}", (int)response.StatusCode, text);
                return null;
            }
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var url = root.TryGetProperty("checkout_url", out var urlEl) ? urlEl.GetString() : null;
            if (id == null || url == null)
            {
                _logger.LogWarning("Mercado Pago order without id or checkout_url: {Body}", text);
                return null;
            }
            return (id, url);
        }

        public async Task<MpOrder?> GetOrderAsync(string orderId)
        {
            using var request = Request(HttpMethod.Get, $"v1/orders/{Uri.EscapeDataString(orderId)}");
            using var response = await _http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Mercado Pago get order {OrderId} failed {Status}: {Body}", orderId, (int)response.StatusCode, text);
                return null;
            }
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            string? paymentId = null, methodType = null;
            if (root.TryGetProperty("transactions", out var tx) && tx.TryGetProperty("payments", out var payments)
                && payments.ValueKind == JsonValueKind.Array && payments.GetArrayLength() > 0)
            {
                var last = payments[payments.GetArrayLength() - 1];
                paymentId = Str(last, "id");
                if (last.TryGetProperty("payment_method", out var pm)) methodType = Str(pm, "type");
            }
            decimal.TryParse(Str(root, "total_paid_amount"), NumberStyles.Number, CultureInfo.InvariantCulture, out var paid);
            return new MpOrder(Str(root, "id") ?? orderId, Str(root, "status") ?? "", Str(root, "status_detail"),
                Str(root, "external_reference"), paid, paymentId, methodType);
        }

        private static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        // MP sends ids as numbers in some resources and as strings in others.
        private static string? Id(JsonElement e, string name) =>
            !e.TryGetProperty(name, out var v) ? null
            : v.ValueKind == JsonValueKind.Number ? v.GetRawText()
            : v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static decimal Dec(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;

        private async Task<JsonDocument?> SendJsonAsync(HttpMethod method, string path, object? body, string what)
        {
            using var request = Request(method, path);
            if (body != null)
            {
                if (method == HttpMethod.Post) request.Headers.Add("X-Idempotency-Key", Guid.NewGuid().ToString());
                request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            }
            using var response = await _http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Mercado Pago {What} failed {Status}: {Body}", what, (int)response.StatusCode, text);
                return null;
            }
            return JsonDocument.Parse(text);
        }

        /// <summary>
        /// Monthly automatic charge: the owner enters the card on MP's page (init_point). The first charge happens on
        /// startDate (end of trial or paid period); null charges right after authorizing.
        /// </summary>
        public async Task<(string Id, string InitPoint)?> CreatePreapprovalAsync(
            string externalReference, string reason, decimal amount, string payerEmail, DateTimeOffset? startDate, string backUrl)
        {
            var recurring = new Dictionary<string, object>
            {
                ["frequency"] = 1,
                ["frequency_type"] = "months",
                ["transaction_amount"] = Math.Round(amount, 2),
                ["currency_id"] = "MXN",
            };
            if (startDate != null) recurring["start_date"] = startDate.Value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
            var body = new Dictionary<string, object?>
            {
                ["reason"] = reason,
                ["external_reference"] = externalReference,
                ["payer_email"] = payerEmail,
                ["auto_recurring"] = recurring,
                ["back_url"] = backUrl,
                ["status"] = "pending",
            };
            using var doc = await SendJsonAsync(HttpMethod.Post, "preapproval", body, "create preapproval");
            if (doc == null) return null;
            var id = Str(doc.RootElement, "id");
            var url = Str(doc.RootElement, "init_point");
            return id == null || url == null ? null : (id, url);
        }

        public async Task<MpPreapproval?> GetPreapprovalAsync(string id)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, $"preapproval/{Uri.EscapeDataString(id)}", null, $"get preapproval {id}");
            if (doc == null) return null;
            var root = doc.RootElement;
            var amount = root.TryGetProperty("auto_recurring", out var ar) ? Dec(ar, "transaction_amount") : 0m;
            return new MpPreapproval(Str(root, "id") ?? id, Str(root, "status") ?? "", Str(root, "external_reference"), amount);
        }

        public async Task<bool> CancelPreapprovalAsync(string id)
        {
            using var doc = await SendJsonAsync(HttpMethod.Put, $"preapproval/{Uri.EscapeDataString(id)}",
                new { status = "cancelled" }, $"cancel preapproval {id}");
            return doc != null;
        }

        public async Task<bool> UpdatePreapprovalAmountAsync(string id, decimal amount)
        {
            using var doc = await SendJsonAsync(HttpMethod.Put, $"preapproval/{Uri.EscapeDataString(id)}",
                new { auto_recurring = new { transaction_amount = Math.Round(amount, 2), currency_id = "MXN" } },
                $"update preapproval amount {id}");
            return doc != null;
        }

        /// <summary>One monthly charge of a preapproval (topic subscription_authorized_payment).</summary>
        public async Task<MpAuthorizedPayment?> GetAuthorizedPaymentAsync(string id)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, $"authorized_payments/{Uri.EscapeDataString(id)}", null, $"get authorized payment {id}");
            return doc == null ? null : ReadAuthorizedPayment(doc.RootElement, id);
        }

        /// <summary>Latest charges of a preapproval, for when a webhook was lost. Null when MP can't be reached.</summary>
        public async Task<List<MpAuthorizedPayment>?> SearchAuthorizedPaymentsAsync(string preapprovalId)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get,
                $"authorized_payments/search?preapproval_id={Uri.EscapeDataString(preapprovalId)}&limit=20", null,
                $"search authorized payments {preapprovalId}");
            if (doc == null) return null;
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return new();
            return results.EnumerateArray().Select(r => ReadAuthorizedPayment(r, "")).ToList();
        }

        private static MpAuthorizedPayment ReadAuthorizedPayment(JsonElement root, string id)
        {
            string? paymentId = null, paymentStatus = null;
            if (root.TryGetProperty("payment", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                paymentId = Id(p, "id");
                paymentStatus = Str(p, "status");
            }
            return new MpAuthorizedPayment(Id(root, "id") ?? id, Str(root, "preapproval_id"), Str(root, "status") ?? "",
                Dec(root, "transaction_amount"), paymentId, paymentStatus);
        }

        /// <summary>Used for refunds and chargebacks (topic payment).</summary>
        public async Task<MpPayment?> GetPaymentAsync(string id)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, $"v1/payments/{Uri.EscapeDataString(id)}", null, $"get payment {id}");
            return doc == null ? null : new MpPayment(Id(doc.RootElement, "id") ?? id, Str(doc.RootElement, "status") ?? "");
        }

        /// <summary>
        /// x-signature is "ts=...,v1=..."; v1 = HMAC-SHA256(secret, "id:{data.id};request-id:{x-request-id};ts:{ts};"),
        /// with an alphanumeric data.id in lower case and missing parts left out of the manifest.
        /// </summary>
        public bool IsValidSignature(string? signatureHeader, string? requestId, string? dataId)
        {
            if (string.IsNullOrWhiteSpace(_settings.WebhookSecret) || string.IsNullOrWhiteSpace(signatureHeader)) return false;
            string? ts = null, v1 = null;
            foreach (var part in signatureHeader.Split(','))
            {
                var kv = part.Split('=', 2, StringSplitOptions.TrimEntries);
                if (kv.Length != 2) continue;
                if (kv[0] == "ts") ts = kv[1];
                else if (kv[0] == "v1") v1 = kv[1];
            }
            if (ts == null || v1 == null) return false;

            var manifest = new StringBuilder();
            if (!string.IsNullOrEmpty(dataId)) manifest.Append($"id:{dataId.ToLowerInvariant()};");
            if (!string.IsNullOrEmpty(requestId)) manifest.Append($"request-id:{requestId};");
            manifest.Append($"ts:{ts};");

            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_settings.WebhookSecret));
            var expected = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(manifest.ToString()))).ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(v1.ToLowerInvariant()));
        }
    }
}
