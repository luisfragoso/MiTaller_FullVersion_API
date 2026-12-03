using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MiTaller.Services;

namespace MiTaller.Controllers
{
    /// <summary>
    /// Mercado Pago notifications. The body is never trusted: after checking the signature the order is
    /// fetched from MP with our token, so a forged call can at most re-read a real order.
    /// </summary>
    [Route("api/payments/mercadopago")]
    [ApiController]
    [AllowAnonymous]
    public class MercadoPagoWebhookController : ControllerBase
    {
        private readonly MercadoPagoClient _mp;
        private readonly SubscriptionService _subscriptions;
        private readonly ILogger<MercadoPagoWebhookController> _logger;

        public MercadoPagoWebhookController(MercadoPagoClient mp, SubscriptionService subscriptions, ILogger<MercadoPagoWebhookController> logger)
        {
            _mp = mp;
            _subscriptions = subscriptions;
            _logger = logger;
        }

        [HttpPost("webhook")]
        public async Task<IActionResult> Webhook()
        {
            var type = Request.Query["type"].FirstOrDefault() ?? Request.Query["topic"].FirstOrDefault();
            var dataId = Request.Query["data.id"].FirstOrDefault() ?? Request.Query["id"].FirstOrDefault();
            if (!_mp.IsValidSignature(Request.Headers["x-signature"], Request.Headers["x-request-id"], dataId))
            {
                _logger.LogWarning("Mercado Pago webhook with invalid signature (type {Type}, id {Id})", type, dataId);
                return Unauthorized();
            }
            if (string.IsNullOrWhiteSpace(dataId)) return Ok();

            // Not answering 2xx makes MP retry later, which is what we want when MP itself can't be read.
            var badGateway = StatusCode(StatusCodes.Status502BadGateway);
            try
            {
                switch (type)
                {
                    case "order":
                        var order = await _mp.GetOrderAsync(dataId);
                        if (order == null) return badGateway;
                        var payment = await _subscriptions.ApplyOrderAsync(order);
                        _logger.LogInformation("Mercado Pago order {OrderId} status {Status}/{Detail} -> payment {PaymentId} {PaymentStatus}",
                            order.Id, order.Status, order.StatusDetail, payment?.Id, payment?.Status);
                        break;
                    case "subscription_preapproval":
                        var preapproval = await _mp.GetPreapprovalAsync(dataId);
                        if (preapproval == null) return badGateway;
                        var subscription = await _subscriptions.ApplyPreapprovalAsync(preapproval, _mp);
                        _logger.LogInformation("Mercado Pago preapproval {Id} status {Status} -> workshop {WorkshopId}",
                            preapproval.Id, preapproval.Status, subscription?.WorkshopId);
                        break;
                    case "subscription_authorized_payment":
                        var charge = await _mp.GetAuthorizedPaymentAsync(dataId);
                        if (charge == null) return badGateway;
                        var chargePayment = await _subscriptions.ApplyAuthorizedPaymentAsync(charge, _mp);
                        _logger.LogInformation("Mercado Pago charge {Id} of preapproval {PreapprovalId} status {Status}/{PaymentStatus} -> payment {PaymentId}",
                            charge.Id, charge.PreapprovalId, charge.Status, charge.PaymentStatus, chargePayment?.Id);
                        break;
                    case "payment":
                        var mpPayment = await _mp.GetPaymentAsync(dataId);
                        if (mpPayment == null) return badGateway;
                        var refunded = await _subscriptions.ApplyPaymentStatusAsync(mpPayment);
                        if (refunded != null)
                            _logger.LogInformation("Mercado Pago payment {Id} {Status} -> payment {PaymentId} refunded", mpPayment.Id, mpPayment.Status, refunded.Id);
                        break;
                }
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Mercado Pago webhook {Type} {Id}: Mercado Pago unavailable", type, dataId);
                return badGateway;
            }
            return Ok();
        }
    }
}
