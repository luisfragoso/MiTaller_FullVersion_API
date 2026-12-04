using System.Globalization;
using Microsoft.AspNetCore.Identity.UI.Services;
using Microsoft.EntityFrameworkCore;
using MiTaller.Data;
using MiTaller.Models.Auth;
using MiTaller.Models.Notification;
using MiTaller.Services.Localization;
using MiTaller.DTO.Subscription;
using MiTaller.Models.Subscription;

namespace MiTaller.Services
{
    /// <summary>
    /// Decides a workshop's effective plan (Pro while in trial, paid period or grace; otherwise Gratis)
    /// and the Gratis limits. Computed on every call, never cached in the JWT, so a payment applies at once.
    /// </summary>
    public class SubscriptionService
    {
        public const string PlanPro = "Pro";
        public const string PlanFree = "Gratis";
        public const string RequiresProError = "plan-requires-pro";
        public const string EmployeeLimitError = "plan-limit-employees";
        public const string VehicleLimitError = "plan-limit-vehicles";

        private readonly DataContext _context;
        private readonly IEmailSender _emailSender;
        private readonly ILogger<SubscriptionService> _logger;

        public SubscriptionService(DataContext context, IEmailSender emailSender, ILogger<SubscriptionService> logger)
        {
            _context = context;
            _emailSender = emailSender;
            _logger = logger;
        }

        public Task<SubscriptionSettings> GetSettingsAsync() => _context.SubscriptionSettings.SingleAsync(s => s.Id == 1);

        /// <summary>Creates the row on first use: the trial runs from signup, or from the launch date for older workshops.</summary>
        public async Task<WorkshopSubscription> GetOrCreateAsync(Guid workshopId)
        {
            var subscription = await _context.WorkshopSubscriptions.FirstOrDefaultAsync(s => s.WorkshopId == workshopId);
            if (subscription != null) return subscription;

            var settings = await GetSettingsAsync();
            var signup = await _context.Workshops.Where(w => w.Id == workshopId).Select(w => w.CreatedAt).SingleAsync();
            var trialStart = signup > settings.LaunchDate ? signup : settings.LaunchDate;
            subscription = new WorkshopSubscription
            {
                WorkshopId = workshopId,
                TrialEndsAt = trialStart.AddDays(settings.TrialDays),
            };
            _context.WorkshopSubscriptions.Add(subscription);
            await _context.SaveChangesAsync();
            return subscription;
        }

        public static bool IsPro(WorkshopSubscription subscription, DateTime now) =>
            now < subscription.TrialEndsAt
            || subscription.CurrentPeriodEnd > now
            || subscription.GraceEndsAt > now;

        public async Task<bool> IsProAsync(Guid workshopId) => IsPro(await GetOrCreateAsync(workshopId), DateTime.Now);

        /// <summary>Null when the workshop may add one more employee, otherwise the error code.</summary>
        public async Task<string?> CheckEmployeeLimitAsync(Guid workshopId)
        {
            if (await IsProAsync(workshopId)) return null;
            var settings = await GetSettingsAsync();
            return await CountEmployeesAsync(workshopId) >= settings.FreeMaxEmployees ? EmployeeLimitError : null;
        }

        /// <summary>Null when the workshop may register one more vehicle this month, otherwise the error code.</summary>
        public async Task<string?> CheckVehicleLimitAsync(Guid workshopId)
        {
            if (await IsProAsync(workshopId)) return null;
            var settings = await GetSettingsAsync();
            return await CountVehiclesThisMonthAsync(workshopId) >= settings.FreeMaxVehiclesPerMonth ? VehicleLimitError : null;
        }

        public async Task<SubscriptionStatusDto> GetStatusAsync(Guid workshopId)
        {
            var subscription = await GetOrCreateAsync(workshopId);
            var settings = await GetSettingsAsync();
            var now = DateTime.Now;
            var annualPrice = settings.MonthlyPrice * settings.AnnualPaidMonths;

            return new SubscriptionStatusDto
            {
                Plan = IsPro(subscription, now) ? PlanPro : PlanFree,
                Status = DisplayStatus(subscription, now),
                InTrial = now < subscription.TrialEndsAt,
                TrialEndsAt = subscription.TrialEndsAt,
                TrialDaysLeft = Math.Max(0, (int)Math.Ceiling((subscription.TrialEndsAt - now).TotalDays)),
                BillingPeriod = subscription.BillingPeriod?.ToString(),
                CurrentPeriodEnd = subscription.CurrentPeriodEnd,
                GraceEndsAt = subscription.GraceEndsAt,
                AutoRenew = subscription.PaymentMethod == PaymentMethod.AutoCard && subscription.MpPreapprovalId != null,
                AutoPending = subscription.MpPendingPreapprovalId != null,
                MonthlyPrice = settings.MonthlyPrice,
                MonthlyTotal = WithIva(settings.MonthlyPrice, settings.IvaRate),
                AnnualPrice = annualPrice,
                AnnualTotal = WithIva(annualPrice, settings.IvaRate),
                IvaRate = settings.IvaRate,
                FreeMaxEmployees = settings.FreeMaxEmployees,
                FreeMaxVehiclesPerMonth = settings.FreeMaxVehiclesPerMonth,
                Employees = await CountEmployeesAsync(workshopId),
                VehiclesThisMonth = await CountVehiclesThisMonthAsync(workshopId),
            };
        }

        // The stored Status only changes on payment events; what the workshop sees depends on today's date.
        public static string DisplayStatus(WorkshopSubscription subscription, DateTime now) =>
            now < subscription.TrialEndsAt ? nameof(SubscriptionStatus.Trial)
            : subscription.CurrentPeriodEnd > now ? subscription.Status.ToString()
            : subscription.GraceEndsAt > now ? nameof(SubscriptionStatus.PastDue)
            : "Free";

        public static SubscriptionPaymentDto ToPaymentDto(SubscriptionPayment p, string? workshopName = null) => new()
        {
            Id = p.Id,
            WorkshopId = p.WorkshopId,
            WorkshopName = workshopName,
            MpPaymentId = p.MpPaymentId,
            BillingPeriod = p.BillingPeriod.ToString(),
            Method = p.Method.ToString(),
            Status = p.Status.ToString(),
            Subtotal = p.Subtotal,
            Discount = p.Discount,
            Iva = p.Iva,
            Total = p.Total,
            PeriodStart = p.PeriodStart,
            PeriodEnd = p.PeriodEnd,
            CreatedAt = p.CreatedAt,
        };

        /// <summary>
        /// Prices a payment of the given period for the workshop, validating the code if one is sent.
        /// Returns the error code instead when the code or channel can't be used.
        /// </summary>
        public async Task<(SubscriptionQuoteDto? Quote, string? Error)> QuoteAsync(Guid workshopId, SubscriptionQuoteRequestDto request)
        {
            if (!Enum.IsDefined(request.BillingPeriod)) return (null, "invalid-period");
            var settings = await GetSettingsAsync();
            var subscription = await GetOrCreateAsync(workshopId);
            var now = DateTime.Now;

            var subtotal = request.BillingPeriod == BillingPeriod.Annual
                ? settings.MonthlyPrice * settings.AnnualPaidMonths
                : settings.MonthlyPrice;

            DiscountCode? code = null;
            if (!string.IsNullOrWhiteSpace(request.Code))
            {
                var text = request.Code.Trim().ToUpperInvariant();
                code = await _context.DiscountCodes.FirstOrDefaultAsync(c => c.Code == text);
                var error = code switch
                {
                    null => "code-not-found",
                    { IsActive: false } => "code-not-found",
                    _ when code.ValidFrom > now => "code-not-started",
                    _ when code.ValidUntil < now => "code-expired",
                    _ when code.BillingPeriod != request.BillingPeriod => "code-wrong-period",
                    _ when code.MaxUses != null && code.UsedCount >= code.MaxUses => "code-max-uses",
                    _ => null,
                };
                if (error != null) return (null, error);
                if (await _context.DiscountRedemptions.AnyAsync(r => r.DiscountCodeId == code!.Id && r.WorkshopId == workshopId))
                    return (null, "code-already-used");
                if (request.DiscountSourceId == null
                    || !await _context.DiscountSources.AnyAsync(s => s.Id == request.DiscountSourceId && s.IsActive))
                    return (null, "invalid-source");
            }

            var discount = code == null ? 0m
                : code.Type == DiscountType.Percent ? Math.Round(subtotal * code.Value / 100, 2)
                : Math.Min(code.Value, subtotal);
            var taxable = subtotal - discount;
            var iva = Math.Round(taxable * settings.IvaRate, 2);

            // A payment starts when the trial or the already-paid period ends, so no paid day is lost.
            var start = new[] { now, subscription.TrialEndsAt, subscription.CurrentPeriodEnd ?? now }.Max();
            var end = request.BillingPeriod == BillingPeriod.Annual ? start.AddYears(1) : start.AddMonths(1);

            return (new SubscriptionQuoteDto
            {
                BillingPeriod = request.BillingPeriod.ToString(),
                Subtotal = subtotal,
                Discount = discount,
                Iva = iva,
                Total = taxable + iva,
                CoverageStart = start,
                CoverageEnd = end,
                Code = code?.Code,
                CodeDescription = code == null ? null : DescribeCode(code),
            }, null);
        }

        public const string PaymentReferencePrefix = "mitaller-pago-";

        /// <summary>
        /// Re-prices on the server (the amount never comes from the client), stores a Pending payment and
        /// creates the Mercado Pago order. Returns the URL to send the owner to, or an error code.
        /// </summary>
        public async Task<(string? CheckoutUrl, int? PaymentId, string? Error)> CreateCheckoutAsync(
            Guid workshopId, SubscriptionQuoteRequestDto request, MercadoPagoClient mp)
        {
            if (!mp.IsConfigured) return (null, null, "payments-not-configured");
            var (quote, error) = await QuoteAsync(workshopId, request);
            if (quote == null) return (null, null, error);

            var codeId = quote.Code == null ? null
                : await _context.DiscountCodes.Where(c => c.Code == quote.Code).Select(c => (int?)c.Id).FirstOrDefaultAsync();
            var payment = new SubscriptionPayment
            {
                WorkshopId = workshopId,
                BillingPeriod = request.BillingPeriod,
                Method = PaymentMethod.Manual,
                Status = PaymentStatus.Pending,
                Subtotal = quote.Subtotal,
                Discount = quote.Discount,
                Iva = quote.Iva,
                Total = quote.Total,
                DiscountCodeId = codeId,
                DiscountSourceId = codeId == null ? null : request.DiscountSourceId,
            };
            _context.SubscriptionPayments.Add(payment);
            await _context.SaveChangesAsync();

            var email = await _context.Workshops.Where(w => w.Id == workshopId).Select(w => w.Email).FirstOrDefaultAsync();
            var title = request.BillingPeriod == BillingPeriod.Annual ? "MiTaller Pro - plan anual" : "MiTaller Pro - plan mensual";
            var order = await mp.CreateOrderAsync($"{PaymentReferencePrefix}{payment.Id}", title, quote.Total, email,
                $"{mp.ReturnUrl}?pago={payment.Id}");
            if (order == null)
            {
                payment.Status = PaymentStatus.Rejected;
                await _context.SaveChangesAsync();
                return (null, null, "payment-provider-error");
            }
            payment.MpOrderId = order.Value.OrderId;
            await _context.SaveChangesAsync();
            return (order.Value.CheckoutUrl, payment.Id, null);
        }

        /// <summary>
        /// Applies what Mercado Pago says about an order to its payment, once: processed = approved and the
        /// paid period starts where the current coverage ends; failed/canceled = rejected. Safe to call repeatedly.
        /// </summary>
        public async Task<SubscriptionPayment?> ApplyOrderAsync(MpOrder order)
        {
            var payment = await FindPaymentAsync(order);
            if (payment == null) return null;

            if (order.Status == "processed" && payment.Status == PaymentStatus.Pending)
            {
                if (order.TotalPaidAmount > 0 && order.TotalPaidAmount < payment.Total)
                    return payment; // partial amounts never activate a plan
                payment.MpPaymentId = order.PaymentId ?? payment.MpPaymentId;
                await ApproveAsync(payment, PaymentMethod.Manual);
            }
            else if (order.Status is "failed" or "canceled" && payment.Status == PaymentStatus.Pending)
            {
                payment.Status = PaymentStatus.Rejected;
                await _context.SaveChangesAsync();
            }
            else if (order.Status == "refunded" && payment.Status == PaymentStatus.Approved)
            {
                await RefundAsync(payment);
            }
            return payment;
        }

        private async Task<SubscriptionPayment?> FindPaymentAsync(MpOrder order)
        {
            var byOrder = await _context.SubscriptionPayments.FirstOrDefaultAsync(p => p.MpOrderId == order.Id);
            if (byOrder != null) return byOrder;
            var reference = order.ExternalReference;
            if (reference == null || !reference.StartsWith(PaymentReferencePrefix)
                || !int.TryParse(reference[PaymentReferencePrefix.Length..], out var id)) return null;
            // Only a payment whose order id was never stored (create call timed out) is matched by reference.
            return await _context.SubscriptionPayments.FirstOrDefaultAsync(p => p.Id == id && p.MpOrderId == null);
        }

        /// <summary>
        /// Marks the payment approved and extends coverage from where it ends today (trial or paid period).
        /// Redeems the payment's code the first time. Returns true when the code was redeemed now.
        /// </summary>
        private async Task<bool> ApproveAsync(SubscriptionPayment payment, PaymentMethod method)
        {
            var settings = await GetSettingsAsync();
            var subscription = await GetOrCreateAsync(payment.WorkshopId);
            var now = DateTime.Now;
            var start = new[] { now, subscription.TrialEndsAt, subscription.CurrentPeriodEnd ?? now }.Max();
            var end = payment.BillingPeriod == BillingPeriod.Annual ? start.AddYears(1) : start.AddMonths(1);

            payment.Status = PaymentStatus.Approved;
            payment.PeriodStart = start;
            payment.PeriodEnd = end;

            subscription.Status = SubscriptionStatus.Active;
            subscription.BillingPeriod = payment.BillingPeriod;
            // A one-off payment while the card charge is on doesn't turn the automatic charge off.
            if (method == PaymentMethod.AutoCard || subscription.MpPreapprovalId == null) subscription.PaymentMethod = method;
            subscription.CurrentPeriodEnd = end;
            subscription.GraceEndsAt = end.AddDays(settings.GraceDays);
            subscription.UpdatedAt = DateTime.UtcNow;

            var redeemed = false;
            if (payment.DiscountCodeId is int codeId && payment.DiscountSourceId is int sourceId
                && !await _context.DiscountRedemptions.AnyAsync(r => r.DiscountCodeId == codeId && r.WorkshopId == payment.WorkshopId))
            {
                var code = await _context.DiscountCodes.SingleAsync(c => c.Id == codeId);
                code.UsedCount++;
                _context.DiscountRedemptions.Add(new DiscountRedemption
                {
                    DiscountCodeId = codeId,
                    WorkshopId = payment.WorkshopId,
                    DiscountSourceId = sourceId,
                });
                subscription.DiscountCodeId = codeId;
                subscription.DiscountChargesRemaining = code.Charges == null ? null : Math.Max(0, code.Charges.Value - 1);
                redeemed = true;
            }
            await _context.SaveChangesAsync();
            await NotifyAsync(payment.WorkshopId, "sub.paid", new object?[] { MoneyText(payment.Total) },
                new object?[] { end.LongDate(await LanguageAsync(payment.WorkshopId)) });
            return redeemed;
        }

        /// <summary>Refund or chargeback: the period this payment paid for is taken off the coverage.</summary>
        private async Task RefundAsync(SubscriptionPayment payment)
        {
            var settings = await GetSettingsAsync();
            var subscription = await GetOrCreateAsync(payment.WorkshopId);
            payment.Status = PaymentStatus.Refunded;
            if (payment.PeriodStart is DateTime from && payment.PeriodEnd is DateTime to && subscription.CurrentPeriodEnd is DateTime end)
            {
                var newEnd = end - (to - from);
                if (newEnd > DateTime.Now)
                {
                    subscription.CurrentPeriodEnd = newEnd;
                    subscription.GraceEndsAt = newEnd.AddDays(settings.GraceDays);
                }
                else
                {
                    // No paid time left: no grace either, the workshop goes to Gratis (or stays in trial).
                    subscription.CurrentPeriodEnd = null;
                    subscription.GraceEndsAt = null;
                }
                subscription.UpdatedAt = DateTime.UtcNow;
            }
            await _context.SaveChangesAsync();
            await NotifyAsync(payment.WorkshopId, "sub.refunded", new object?[] { MoneyText(payment.Total) }, Array.Empty<object?>());
        }

        public const string AutoReferencePrefix = "mitaller-auto-";

        // The code and channel travel in the preapproval reference until the first charge redeems them.
        private static (Guid WorkshopId, int? CodeId, int? SourceId)? ParseAutoReference(string? reference)
        {
            if (reference == null || !reference.StartsWith(AutoReferencePrefix)) return null;
            var parts = reference[AutoReferencePrefix.Length..].Split('-');
            if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out var workshopId)
                || !int.TryParse(parts[1], out var codeId) || !int.TryParse(parts[2], out var sourceId)) return null;
            return (workshopId, codeId == 0 ? null : codeId, sourceId == 0 ? null : sourceId);
        }

        /// <summary>
        /// Monthly automatic charge: prices on the server and returns MP's page where the owner authorizes the card.
        /// The first charge is when the trial or the paid period ends.
        /// </summary>
        public async Task<(string? Url, string? Error)> CreateAutoCheckoutAsync(
            Guid workshopId, SubscriptionQuoteRequestDto request, MercadoPagoClient mp)
        {
            if (!mp.IsConfigured) return (null, "payments-not-configured");
            if (request.BillingPeriod != BillingPeriod.Monthly) return (null, "invalid-period");
            var subscription = await GetOrCreateAsync(workshopId);
            if (subscription.MpPreapprovalId != null) return (null, "auto-already-active");
            var (quote, error) = await QuoteAsync(workshopId, request);
            if (quote == null) return (null, error);

            var workshop = await _context.Workshops.SingleAsync(w => w.Id == workshopId);
            var payerEmail = string.IsNullOrWhiteSpace(request.PayerEmail) ? workshop.Email : request.PayerEmail.Trim();
            if (string.IsNullOrWhiteSpace(payerEmail) || !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(payerEmail))
                return (null, "missing-email");
            var codeId = quote.Code == null ? null
                : await _context.DiscountCodes.Where(c => c.Code == quote.Code).Select(c => (int?)c.Id).FirstOrDefaultAsync();
            var reference = $"{AutoReferencePrefix}{workshopId:N}-{codeId ?? 0}-{(codeId == null ? 0 : request.DiscountSourceId ?? 0)}";
            // MP needs a start date in the future; anything within the hour is charged right away instead.
            DateTimeOffset? startDate = quote.CoverageStart > DateTime.Now.AddHours(1) ? new DateTimeOffset(quote.CoverageStart) : null;

            var created = await mp.CreatePreapprovalAsync(reference, T.Get(Lang.Of(workshop), "sub.reason.monthly"),
                quote.Total, payerEmail, startDate, $"{mp.ReturnUrl}?auto=1");
            if (created == null) return (null, "payment-provider-error");
            subscription.MpPendingPreapprovalId = created.Value.Id;
            subscription.MpPendingSince = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            return (created.Value.InitPoint, null);
        }

        /// <summary>Owner back from MP: checks the given preapproval, or the pending one when MP's return lost the id.</summary>
        public async Task SyncAutoAsync(Guid workshopId, string? preapprovalId, MercadoPagoClient mp)
        {
            if (!mp.IsConfigured) return;
            var id = string.IsNullOrWhiteSpace(preapprovalId) ? (await GetOrCreateAsync(workshopId)).MpPendingPreapprovalId : preapprovalId;
            if (id == null) return;
            var preapproval = await mp.GetPreapprovalAsync(id);
            if (preapproval != null) await ApplyPreapprovalAsync(preapproval, mp, workshopId);
        }

        /// <summary>
        /// Safety net for lost webhooks: settles pending authorizations and looks for charges of plans whose
        /// paid period already ended. Pending ones nobody finished are dropped after 2 days.
        /// </summary>
        public async Task<int> ReconcileAutoChargesAsync(MercadoPagoClient mp)
        {
            if (!mp.IsConfigured) return 0;
            var changed = 0;
            var pending = await _context.WorkshopSubscriptions.Where(s => s.MpPendingPreapprovalId != null).ToListAsync();
            foreach (var s in pending)
            {
                var preapproval = await mp.GetPreapprovalAsync(s.MpPendingPreapprovalId!);
                if (preapproval == null) continue;
                if (preapproval.Status == "pending")
                {
                    if (s.MpPendingSince > DateTime.UtcNow.AddDays(-2)) continue;
                    s.MpPendingPreapprovalId = null;
                    s.MpPendingSince = null;
                    await _context.SaveChangesAsync();
                    continue;
                }
                await ApplyPreapprovalAsync(preapproval, mp, s.WorkshopId);
                changed++;
            }

            var now = DateTime.Now;
            var overdue = await _context.WorkshopSubscriptions
                .Where(s => s.MpPreapprovalId != null && (s.CurrentPeriodEnd == null || s.CurrentPeriodEnd < now))
                .Select(s => s.MpPreapprovalId!).ToListAsync();
            foreach (var preapprovalId in overdue)
            {
                var charges = await mp.SearchAuthorizedPaymentsAsync(preapprovalId);
                foreach (var charge in charges ?? new())
                {
                    if (charge.PaymentId == null
                        || await _context.SubscriptionPayments.AnyAsync(p => p.MpPaymentId == charge.PaymentId)) continue;
                    try
                    {
                        if (await ApplyAuthorizedPaymentAsync(charge, mp) != null) changed++;
                    }
                    catch (HttpRequestException ex)
                    {
                        _logger.LogWarning(ex, "Could not settle charge {Charge} of preapproval {Preapproval}", charge.Id, preapprovalId);
                    }
                }
            }
            return changed;
        }

        /// <summary>
        /// Applies a preapproval's state: authorized = automatic charge on (an older one is canceled at MP);
        /// cancelled/paused = off, keeping what's paid. expectedWorkshopId guards the owner's sync call.
        /// </summary>
        public async Task<WorkshopSubscription?> ApplyPreapprovalAsync(MpPreapproval preapproval, MercadoPagoClient mp, Guid? expectedWorkshopId = null)
        {
            var parsed = ParseAutoReference(preapproval.ExternalReference);
            if (parsed == null || (expectedWorkshopId != null && parsed.Value.WorkshopId != expectedWorkshopId)) return null;
            var subscription = await GetOrCreateAsync(parsed.Value.WorkshopId);

            if (preapproval.Status == "authorized" && subscription.MpPreapprovalId != preapproval.Id)
            {
                var previous = subscription.MpPreapprovalId;
                subscription.MpPreapprovalId = preapproval.Id;
                subscription.PaymentMethod = PaymentMethod.AutoCard;
                subscription.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
                if (previous != null) await mp.CancelPreapprovalAsync(previous);
            }
            else if (preapproval.Status is "cancelled" or "paused" && subscription.MpPreapprovalId == preapproval.Id)
            {
                subscription.MpPreapprovalId = null;
                subscription.PaymentMethod = subscription.CurrentPeriodEnd > DateTime.Now ? PaymentMethod.Manual : PaymentMethod.None;
                subscription.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
                await NotifyAsync(subscription.WorkshopId, "sub.autoCanceled", Array.Empty<object?>(), Array.Empty<object?>());
            }
            if (subscription.MpPendingPreapprovalId == preapproval.Id && preapproval.Status != "pending")
            {
                subscription.MpPendingPreapprovalId = null;
                subscription.MpPendingSince = null;
                await _context.SaveChangesAsync();
            }
            return subscription;
        }

        /// <summary>
        /// One monthly charge attempt. Stored once per MP payment id; approved extends a month, rejected warns the
        /// owner (MP retries on its own and the grace days still apply). Throws when MP can't be reached so MP retries.
        /// </summary>
        public async Task<SubscriptionPayment?> ApplyAuthorizedPaymentAsync(MpAuthorizedPayment charge, MercadoPagoClient mp)
        {
            if (charge.PaymentId == null || charge.PreapprovalId == null) return null; // scheduled, not attempted yet
            PaymentStatus? status = charge.PaymentStatus switch
            {
                "approved" => PaymentStatus.Approved,
                "rejected" or "cancelled" => PaymentStatus.Rejected,
                _ => null,
            };
            if (status == null) return null;
            var existing = await _context.SubscriptionPayments.FirstOrDefaultAsync(p => p.MpPaymentId == charge.PaymentId);
            if (existing != null) return existing;

            var preapproval = await mp.GetPreapprovalAsync(charge.PreapprovalId)
                ?? throw new HttpRequestException($"Mercado Pago preapproval {charge.PreapprovalId} unavailable");
            var parsed = ParseAutoReference(preapproval.ExternalReference);
            if (parsed == null) return null;
            var subscription = await ApplyPreapprovalAsync(preapproval, mp);
            if (subscription == null) return null;

            var settings = await GetSettingsAsync();
            var iva = Math.Round(charge.Amount - charge.Amount / (1 + settings.IvaRate), 2);
            var taxable = charge.Amount - iva;
            var payment = new SubscriptionPayment
            {
                WorkshopId = subscription.WorkshopId,
                BillingPeriod = BillingPeriod.Monthly,
                Method = PaymentMethod.AutoCard,
                Status = PaymentStatus.Pending,
                Subtotal = Math.Max(settings.MonthlyPrice, taxable),
                Discount = Math.Max(0, settings.MonthlyPrice - taxable),
                Iva = iva,
                Total = charge.Amount,
                MpPaymentId = charge.PaymentId,
                DiscountCodeId = parsed.Value.CodeId,
                DiscountSourceId = parsed.Value.SourceId,
            };
            _context.SubscriptionPayments.Add(payment);

            if (status == PaymentStatus.Rejected)
            {
                payment.Status = PaymentStatus.Rejected;
                // MP retries a declined charge several times; one warning every 3 days is enough.
                var since = DateTime.UtcNow.AddDays(-3);
                var warnedRecently = await _context.SubscriptionPayments.AnyAsync(p => p.WorkshopId == subscription.WorkshopId
                    && p.Method == PaymentMethod.AutoCard && p.Status == PaymentStatus.Rejected && p.CreatedAt > since);
                await _context.SaveChangesAsync();
                if (!warnedRecently)
                    await NotifyAsync(subscription.WorkshopId, "sub.autoFailed", Array.Empty<object?>(), new object?[] { MoneyText(charge.Amount) });
                return payment;
            }

            var redeemed = await ApproveAsync(payment, PaymentMethod.AutoCard);
            if (!redeemed && subscription.DiscountChargesRemaining > 0)
            {
                subscription.DiscountChargesRemaining--;
                await _context.SaveChangesAsync();
            }
            // Once the code's charges are used up (or the price changed in Portal Admin) the next charges use the full price.
            var discounted = subscription.DiscountCodeId != null && subscription.DiscountChargesRemaining != 0;
            var fullTotal = WithIva(settings.MonthlyPrice, settings.IvaRate);
            if (!discounted && preapproval.Amount != fullTotal)
                await mp.UpdatePreapprovalAmountAsync(preapproval.Id, fullTotal);
            return payment;
        }

        /// <summary>Owner turns the automatic charge off; the coverage already paid stays.</summary>
        public async Task<string?> CancelAutoAsync(Guid workshopId, MercadoPagoClient mp)
        {
            var subscription = await GetOrCreateAsync(workshopId);
            var id = subscription.MpPreapprovalId;
            if (id == null) return "auto-not-active";
            // Cleared first so MP's "cancelled" webhook finds nothing to do and doesn't send the "canceled" notice.
            subscription.MpPreapprovalId = null;
            subscription.PaymentMethod = subscription.CurrentPeriodEnd > DateTime.Now ? PaymentMethod.Manual : PaymentMethod.None;
            await _context.SaveChangesAsync();
            if (await mp.CancelPreapprovalAsync(id)) return null;
            subscription.MpPreapprovalId = id;
            subscription.PaymentMethod = PaymentMethod.AutoCard;
            await _context.SaveChangesAsync();
            return "payment-provider-error";
        }

        /// <summary>Refunds and chargebacks of any approved payment (topic payment).</summary>
        public async Task<SubscriptionPayment?> ApplyPaymentStatusAsync(MpPayment mpPayment)
        {
            if (mpPayment.Status is not ("refunded" or "charged_back")) return null;
            var payment = await _context.SubscriptionPayments.FirstOrDefaultAsync(p => p.MpPaymentId == mpPayment.Id && p.Status == PaymentStatus.Approved);
            if (payment != null) await RefundAsync(payment);
            return payment;
        }

        /// <summary>
        /// Renewal reminder 7 days before a manually paid period ends, and a notice when it has ended (grace days).
        /// Each goes out once per period. Returns how many were sent.
        /// </summary>
        public async Task<int> SendRenewalNoticesAsync()
        {
            var now = DateTime.Now;
            var soon = now.AddDays(7);
            var sent = 0;
            var due = await _context.WorkshopSubscriptions
                .Where(s => s.CurrentPeriodEnd != null && s.MpPreapprovalId == null
                    && s.CurrentPeriodEnd > now && s.CurrentPeriodEnd <= soon && s.RenewalReminderFor != s.CurrentPeriodEnd)
                .ToListAsync();
            foreach (var s in due)
            {
                s.RenewalReminderFor = s.CurrentPeriodEnd;
                await _context.SaveChangesAsync();
                await NotifyAsync(s.WorkshopId, "sub.renewal", new object?[] { s.CurrentPeriodEnd!.Value.LongDate(await LanguageAsync(s.WorkshopId)) }, Array.Empty<object?>());
                sent++;
            }
            // LFPC art. 76 Bis VIII: notice at least 5 natural days before each automatic charge (the first one is at trial end).
            var autoDue = (await _context.WorkshopSubscriptions
                    .Where(s => s.MpPreapprovalId != null && (s.CurrentPeriodEnd ?? s.TrialEndsAt) > now
                        && (s.CurrentPeriodEnd ?? s.TrialEndsAt) <= soon)
                    .ToListAsync())
                .Where(s => s.RenewalReminderFor != (s.CurrentPeriodEnd ?? s.TrialEndsAt)).ToList();
            if (autoDue.Count > 0)
            {
                var settings = await GetSettingsAsync();
                var fullTotal = WithIva(settings.MonthlyPrice, settings.IvaRate);
                foreach (var s in autoDue)
                {
                    var chargeDate = s.CurrentPeriodEnd ?? s.TrialEndsAt;
                    s.RenewalReminderFor = chargeDate;
                    await _context.SaveChangesAsync();
                    var discounted = s.DiscountCodeId != null && s.DiscountChargesRemaining != 0;
                    decimal? amount = discounted
                        ? (await _context.SubscriptionPayments
                            .Where(p => p.WorkshopId == s.WorkshopId && p.Method == PaymentMethod.AutoCard && p.Status == PaymentStatus.Approved)
                            .OrderByDescending(p => p.CreatedAt).Select(p => (decimal?)p.Total).FirstOrDefaultAsync())
                        : fullTotal;
                    var date = chargeDate.LongDate(await LanguageAsync(s.WorkshopId));
                    await NotifyAsync(s.WorkshopId, amount == null ? "sub.autoUpcomingNoAmount" : "sub.autoUpcoming",
                        new object?[] { date }, new object?[] { amount == null ? null : MoneyText(amount.Value) });
                    sent++;
                }
            }
            var expired = await _context.WorkshopSubscriptions
                .Where(s => s.CurrentPeriodEnd != null && s.CurrentPeriodEnd <= now && s.GraceEndsAt > now
                    && s.ExpiredNoticeFor != s.CurrentPeriodEnd)
                .ToListAsync();
            foreach (var s in expired)
            {
                s.ExpiredNoticeFor = s.CurrentPeriodEnd;
                await _context.SaveChangesAsync();
                await NotifyAsync(s.WorkshopId, "sub.expired", Array.Empty<object?>(), new object?[] { s.GraceEndsAt!.Value.LongDate(await LanguageAsync(s.WorkshopId)) });
                sent++;
            }
            return sent;
        }

        private async Task<string> LanguageAsync(Guid workshopId) => await _context.LanguageOfAsync(workshopId);

        private static string MoneyText(decimal amount) => amount.ToString("#,##0.00", CultureInfo.InvariantCulture);

        // Bell (also pushed) + email to the workshop owner, in the owner's language.
        private async Task NotifyAsync(Guid workshopId, string prefix, object?[] titleArgs, object?[] contentArgs)
        {
            var workshop = await _context.Workshops.FindAsync(workshopId);
            if (workshop == null || workshop.IsDeleted) return;
            var lang = Lang.Of(workshop);
            var title = T.Get(lang, $"{prefix}.title", titleArgs);
            var content = T.Get(lang, $"{prefix}.content", contentArgs);
            _context.Notifications.Add(new Notifications
            {
                UserId = workshopId,
                UserType = UserType.Workshop,
                Title = title,
                Content = content,
                Event = "Subscription",
            });
            await _context.SaveChangesAsync();
            if (string.IsNullOrWhiteSpace(workshop.Email)) return;
            try
            {
                await _emailSender.SendEmailAsync(workshop.Email, T.Get(lang, $"{prefix}.subject"),
                    EmailLayout.Notice(lang, T.Get(lang, $"{prefix}.heading"), $"{title}. {content}", T.Get(lang, $"{prefix}.sub")));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Subscription email {Prefix} to workshop {WorkshopId} failed", prefix, workshopId);
            }
        }

        private static string DescribeCode(DiscountCode code)
        {
            var value = code.Type == DiscountType.Percent ? $"{code.Value:0.##}%" : $"${code.Value:N2}";
            var charges = code.Charges switch
            {
                null => "en todos tus cobros",
                1 => "en tu primer cobro",
                var n => $"en tus primeros {n} cobros",
            };
            return $"{value} de descuento {charges}";
        }

        public static decimal WithIva(decimal amount, decimal ivaRate) => Math.Round(amount * (1 + ivaRate), 2);

        private Task<int> CountEmployeesAsync(Guid workshopId) =>
            _context.WorkshopEmployees.CountAsync(e => e.WorkshopId == workshopId && !e.IsDeleted);

        // Inspection.InspectionDate is set by the server (local time), so it can't be backdated to dodge the limit.
        private Task<int> CountVehiclesThisMonthAsync(Guid workshopId)
        {
            var now = DateTime.Now;
            var monthStart = new DateTime(now.Year, now.Month, 1);
            return _context.Inspections.CountAsync(i => i.WorkshopId == workshopId && i.LegacySource == null && i.InspectionDate >= monthStart);
        }
    }
}
