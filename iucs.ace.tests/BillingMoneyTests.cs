using System.Net;
using System.Security.Cryptography;
using System.Text;
using iucs.ace.api.Controllers;
using iucs.ace.api.Data;
using iucs.ace.api.Services;
using iucs.ace.api.Services.Payments;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Common.Interfaces;
using iucs.ace.application.Dto.Billing;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Academics;
using iucs.ace.domain.Entities.Billing;
using iucs.ace.domain.Entities.Integrations;
using iucs.ace.domain.Entities.Resources;
using iucs.ace.domain.Entities.Sessions;
using iucs.ace.domain.Entities.Users;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace iucs.ace.tests
{
    /// <summary>Late, duplicate and excess gateway payments, refunds, cancellation and fee reminders.</summary>
    public class BillingMoneyTests : IDisposable
    {
        private readonly TestDatabase _db = new();
        private readonly FakeEmailSender _email = new();
        private readonly UniqueLinkGateway _gateway = new();

        public void Dispose() => _db.Dispose();

        // ---- Item 1: late gateway successes ----

        [Fact]
        public async Task Superseded_link_paid_late_credits_the_invoice_once_however_often_the_webhook_repeats()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            var oldLink = await PayOnlineAsync(parent, invoice);
            await PayOnlineAsync(parent, invoice);
            Assert.Equal(TransactionStatus.Failed, (await TransactionAsync(oldLink)).Status);

            for (var i = 0; i < 3; i++)
            {
                await Billing().SettleGatewayTransactionAsync(oldLink, true, "pay_1", null);
            }

            var stored = await InvoiceAsync(invoice);
            Assert.Equal(1000, stored.AmountPaid);
            Assert.Equal(InvoiceStatus.Paid, stored.Status);
            var paid = await TransactionAsync(oldLink);
            Assert.Equal(TransactionStatus.Success, paid.Status);
            Assert.Null(paid.FailureReason);
            Assert.StartsWith("RCP-", paid.ReceiptNumber);
            Assert.Single(_email.Sent, m => m.To == "parent@test.com" && m.Subject.StartsWith("Payment received"));
        }

        [Fact]
        public async Task Late_payment_over_the_balance_is_capped_and_the_excess_reaches_audit_and_admins()
        {
            await _db.SeedUserAsync("admin@test.com", "x", UserRole.Admin);
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            var oldLink = await PayOnlineAsync(parent, invoice);
            await PayOnlineAsync(parent, invoice);
            await Billing().RecordPaymentAsync(invoice, new RecordPaymentRequest { Amount = 400 });
            _email.Sent.Clear();

            await Billing().SettleGatewayTransactionAsync(oldLink, true, "pay_1", null);
            await Billing().SettleGatewayTransactionAsync(oldLink, true, "pay_1", null);

            Assert.Equal(1000, (await InvoiceAsync(invoice)).AmountPaid);
            Assert.Equal(1, await AuditCountAsync("partialOverpayment"));
            Assert.Single(_email.Sent, m => m.To == "admin@test.com" && m.Body.Contains("400.00 INR is over the balance"));
        }

        [Fact]
        public async Task Both_links_paid_credits_the_invoice_once_and_flags_the_second()
        {
            await _db.SeedUserAsync("admin@test.com", "x", UserRole.Admin);
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            var first = await PayOnlineAsync(parent, invoice);
            var second = await PayOnlineAsync(parent, invoice);

            await Billing().SettleGatewayTransactionAsync(second, true, "pay_2", null);
            await Billing().SettleGatewayTransactionAsync(first, true, "pay_1", null);

            Assert.Equal(1000, (await InvoiceAsync(invoice)).AmountPaid);
            Assert.Equal(1, await AuditCountAsync("\"overpayment\""));
            Assert.Single(_email.Sent, m => m.To == "admin@test.com" && m.Body.Contains("already paid in full"));
            Assert.Single(_email.Sent, m => m.To == "parent@test.com" && m.Subject.StartsWith("Payment received"));
        }

        [Fact]
        public async Task Payment_on_a_cancelled_invoice_is_kept_off_it_and_flagged_once()
        {
            await _db.SeedUserAsync("admin@test.com", "x", UserRole.Admin);
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            var link = await PayOnlineAsync(parent, invoice);
            await Billing().CancelInvoiceAsync(invoice, new CancelInvoiceRequest());
            _email.Sent.Clear();

            await Billing().SettleGatewayTransactionAsync(link, true, "pay_1", null);
            await Billing().SettleGatewayTransactionAsync(link, true, "pay_1", null);

            var stored = await InvoiceAsync(invoice);
            Assert.Equal(InvoiceStatus.Cancelled, stored.Status);
            Assert.Equal(0, stored.AmountPaid);
            Assert.Equal(TransactionStatus.Success, (await TransactionAsync(link)).Status); // the money exists, so it can be refunded
            Assert.Equal(1, await AuditCountAsync("\"overpayment\""));
            Assert.Single(_email.Sent, m => m.To == "admin@test.com" && m.Body.Contains("NOT applied"));
            Assert.DoesNotContain(_email.Sent, m => m.To == "parent@test.com");
        }

        [Fact]
        public async Task Late_payment_already_recorded_by_hand_is_not_credited_again()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            var oldLink = await PayOnlineAsync(parent, invoice, 300);
            await PayOnlineAsync(parent, invoice);
            await Billing().RecordPaymentAsync(invoice, new RecordPaymentRequest { Amount = 300, GatewayTransactionId = "pay_1" });

            await Billing().SettleGatewayTransactionAsync(oldLink, true, "pay_1", null);
            await Billing().SettleGatewayTransactionAsync(oldLink, true, "pay_1", null);

            Assert.Equal(300, (await InvoiceAsync(invoice)).AmountPaid);
            Assert.Equal(1, await AuditCountAsync("alreadyRecordedByHand"));
        }

        [Fact]
        public async Task Late_payment_in_the_invoices_old_currency_is_flagged_not_applied()
        {
            var (parent, invoice) = await SeedInvoiceAsync(5000);
            var link = await PayOnlineAsync(parent, invoice);
            var row = await _db.Context.Invoices.SingleAsync(i => i.Id == invoice);
            row.Currency = "USD";
            row.Amount = 60;
            await _db.Context.SaveChangesAsync();

            await Billing().SettleGatewayTransactionAsync(link, true, "pay_1", null);

            Assert.Equal(0, (await InvoiceAsync(invoice)).AmountPaid);
            Assert.Equal(1, await AuditCountAsync("currencyMismatch"));
        }

        [Fact]
        public async Task Failure_event_after_success_changes_nothing()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            var link = await PayOnlineAsync(parent, invoice);
            await Billing().SettleGatewayTransactionAsync(link, true, "pay_1", null);
            await Billing().SettleGatewayTransactionAsync(link, false, null, "expired");

            Assert.Equal(TransactionStatus.Success, (await TransactionAsync(link)).Status);
            Assert.Equal(1000, (await InvoiceAsync(invoice)).AmountPaid);
        }

        [Fact]
        public async Task Reconcile_job_settles_recent_superseded_links_and_ignores_old_ones()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            var ancient = await PayOnlineAsync(parent, invoice, 100);
            var recent = await PayOnlineAsync(parent, invoice, 250);
            await PayOnlineAsync(parent, invoice);
            await _db.Context.PaymentTransactions.Where(t => t.GatewayTransactionId == ancient)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CreatedAtUtc, DateTime.UtcNow.AddDays(-10)));
            _gateway.Paid.Add(ancient);
            _gateway.Paid.Add(recent);

            await Job().ReconcilePendingGatewayPaymentsAsync(DateTime.UtcNow, default);
            await Job().ReconcilePendingGatewayPaymentsAsync(DateTime.UtcNow, default);

            Assert.Equal(250, (await InvoiceAsync(invoice)).AmountPaid);
            Assert.DoesNotContain(ancient, _gateway.Polled);
        }

        [Fact]
        public async Task Parents_verify_now_finds_money_paid_on_an_older_link()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            var oldLink = await PayOnlineAsync(parent, invoice);
            await PayOnlineAsync(parent, invoice);
            _gateway.Paid.Add(oldLink);

            var result = await Billing().ReconcileInvoicePaymentAsync(parent, invoice);

            Assert.Equal(InvoiceStatus.Paid, result.Status);
        }

        // ---- Razorpay order.paid (in-page checkout) ----

        [Fact]
        public async Task Order_paid_webhook_settles_an_in_page_checkout_once_even_with_the_browser_verify()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            await SeedRazorpayWebhookSecretAsync();
            var checkout = await Billing().StartParentInlineCheckoutAsync(parent, invoice, new InitiateParentPaymentRequest { MethodKey = "razorpay" });
            var body = OrderPaid(checkout.OrderId!);

            Assert.IsType<UnauthorizedResult>(await WebhookAsync(body, "wrong-secret"));
            Assert.Equal(0, (await InvoiceAsync(invoice)).AmountPaid);

            Assert.IsType<OkResult>(await WebhookAsync(body));
            Assert.IsType<OkResult>(await WebhookAsync(body));
            await Billing().VerifyParentInlineCheckoutAsync(parent, invoice,
                new VerifyInlineCheckoutRequest { OrderId = checkout.OrderId!, PaymentId = "pay_9", Signature = "valid" });

            var stored = await InvoiceAsync(invoice);
            Assert.Equal(1000, stored.AmountPaid);
            Assert.Equal(InvoiceStatus.Paid, stored.Status);
            Assert.Equal($"{checkout.OrderId}|pay_9", (await TransactionAsync(checkout.OrderId!)).GatewayTransactionId);
            Assert.Single(_email.Sent, m => m.To == "parent@test.com" && m.Subject.StartsWith("Payment received"));
        }

        [Fact]
        public async Task Order_paid_for_the_order_behind_a_payment_link_does_not_credit_twice()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            await SeedRazorpayWebhookSecretAsync();
            var link = await PayOnlineAsync(parent, invoice, 400);
            await Billing().SettleGatewayTransactionAsync(link, true, "pay_9", null);

            Assert.IsType<OkResult>(await WebhookAsync(OrderPaid("order_behind_the_link")));

            Assert.Equal(400, (await InvoiceAsync(invoice)).AmountPaid);
        }

        /// <summary>The fields used from Razorpay's documented order.paid sample.</summary>
        private static string OrderPaid(string orderId) =>
            "{\"entity\":\"event\",\"event\":\"order.paid\",\"contains\":[\"payment\",\"order\"],\"payload\":{"
            + "\"payment\":{\"entity\":{\"id\":\"pay_9\",\"order_id\":\"" + orderId + "\",\"status\":\"captured\"}},"
            + "\"order\":{\"entity\":{\"id\":\"" + orderId + "\",\"status\":\"paid\"}}}}";

        private async Task SeedRazorpayWebhookSecretAsync()
        {
            _db.Context.Add(new Integration { Key = "razorpay", Name = "Razorpay", Category = IntegrationCategory.PaymentGateway, IsEnabled = true, ConfigJson = "{\"webhookSecret\":\"whsec\"}" });
            await _db.Context.SaveChangesAsync();
        }

        private Task<IActionResult> WebhookAsync(string body, string secret = "whsec")
        {
            var http = new DefaultHttpContext();
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            http.Request.Headers["X-Razorpay-Signature"] =
                Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
            var uow = _db.CreateConcurrentSession().UnitOfWork;
            return new PaymentsWebhookController(Billing(uow), uow, NullLogger<PaymentsWebhookController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            }.Razorpay(default);
        }

        // ---- Item 2: refunds ----

        [Theory]
        [InlineData("plink_1|pay_9", "api.razorpay.com/v1/payments/pay_9/refund")]
        [InlineData("order_1|pay_9", "api.razorpay.com/v1/payments/pay_9/refund")]
        [InlineData("RN-1|777", "sandbox.cashfree.com/pg/orders/777/refunds")]
        public async Task Refund_goes_to_the_gateway_that_took_the_payment(string reference, string expectedUrl)
        {
            await EnableGatewaysAsync();
            var http = new RecordingHttp();
            var transaction = new PaymentTransaction { GatewayTransactionId = reference, Currency = "INR" };

            // The account's own provider is deliberately the other one / none.
            var account = new PaymentAccount { Name = "P", GatewayProvider = reference.StartsWith("RN-") ? "razorpay" : "cash", GatewayAccountRef = "p" };
            var dispatcher = Dispatcher(http, "Production");

            Assert.Null(await dispatcher.GetRefundBlockerAsync(transaction));
            await dispatcher.RefundAsync(transaction, account, 10);

            Assert.Contains(expectedUrl, Assert.Single(http.Urls));
        }

        [Theory]
        [InlineData("Production", null)]
        [InlineData("Staging", "UTR123")]
        [InlineData("Production", "plink_1")] // no payment id
        [InlineData("Production", "SIM-1")]
        public async Task Outside_development_a_refund_without_a_gateway_is_refused_not_simulated(string environment, string? reference)
        {
            await EnableGatewaysAsync();
            var http = new RecordingHttp();
            var transaction = new PaymentTransaction { GatewayTransactionId = reference };
            var account = new PaymentAccount { Name = "P", GatewayProvider = "razorpay", GatewayAccountRef = "p" };
            var dispatcher = Dispatcher(http, environment);

            Assert.Contains("refunded manually", await dispatcher.GetRefundBlockerAsync(transaction));
            await Assert.ThrowsAsync<DomainValidationException>(() => dispatcher.RefundAsync(transaction, account, 10));
            await Assert.ThrowsAsync<DomainValidationException>(() => Simulated(environment).RefundAsync(transaction, account, 10));
            Assert.Empty(http.Urls);
        }

        [Fact]
        public async Task Refund_with_the_gateway_switched_off_is_refused_and_development_still_simulates()
        {
            var transaction = new PaymentTransaction { GatewayTransactionId = "plink_1|pay_9" };
            var account = new PaymentAccount { Name = "P", GatewayProvider = "razorpay", GatewayAccountRef = "p" };

            Assert.Contains("turned off", await Dispatcher(new RecordingHttp(), "Production").GetRefundBlockerAsync(transaction));

            var development = Dispatcher(new RecordingHttp(), "Development");
            Assert.Null(await development.GetRefundBlockerAsync(transaction));
            Assert.StartsWith("SIM-REFUND-", (await development.RefundAsync(transaction, account, 10)).GatewayRefundId);
        }

        [Fact]
        public async Task Ineligible_refund_stays_requested_then_closes_with_a_manual_reference()
        {
            var refund = await SeedRefundAsync(PaymentMethod.Other);
            _gateway.Blocker = "not an online payment";

            await Assert.ThrowsAsync<DomainValidationException>(() => Billing().ReviewRefundAsync(refund, new ReviewRefundRequest { Approve = true }));
            Assert.Equal(RefundStatus.Requested, (await RefundAsync(refund)).Status);
            Assert.DoesNotContain(_email.Sent, m => m.Subject.StartsWith("Your refund has been processed"));

            var done = await Billing().ReviewRefundAsync(refund,
                new ReviewRefundRequest { Approve = true, RefundedManually = true, ManualReference = " UTR123 " });

            Assert.Equal(RefundStatus.Processed, done.Status);
            Assert.Equal("MANUAL:UTR123", (await RefundAsync(refund)).GatewayRefundId);
            Assert.Equal(0, _gateway.Refunds);
            Assert.Equal(1, await AuditCountAsync("refundedManually"));
            Assert.Single(_email.Sent, m => m.Subject.StartsWith("Your refund has been processed"));
        }

        [Theory]
        [InlineData(true, true, null)]
        [InlineData(true, true, "  ")]
        [InlineData(true, false, "UTR123")] // must not fall through to a gateway refund
        [InlineData(false, true, "UTR123")]
        public async Task Half_filled_manual_refund_is_rejected(bool approve, bool manual, string? reference)
        {
            var refund = await SeedRefundAsync(PaymentMethod.Other);
            await Assert.ThrowsAsync<DomainValidationException>(() => Billing().ReviewRefundAsync(refund,
                new ReviewRefundRequest { Approve = approve, RefundedManually = manual, ManualReference = reference }));
            Assert.Equal(RefundStatus.Requested, (await RefundAsync(refund)).Status);
            Assert.Equal(0, _gateway.Refunds);
        }

        [Fact]
        public async Task Cash_refund_needs_no_gateway_and_no_reference()
        {
            var refund = await SeedRefundAsync(PaymentMethod.Cash);
            _gateway.Blocker = "never asked";
            var done = await Billing().ReviewRefundAsync(refund, new ReviewRefundRequest { Approve = true });
            Assert.Equal(RefundStatus.Processed, done.Status);
            Assert.Null(done.GatewayRefundId);
            Assert.Equal(0, _gateway.Refunds);
        }

        [Fact]
        public async Task Refund_parked_by_a_gateway_error_closes_manually_only_once_it_is_old_enough()
        {
            var refund = await SeedRefundAsync(PaymentMethod.Other);
            _gateway.RefundFailure = new TimeoutException();
            await Assert.ThrowsAsync<TimeoutException>(() => Billing().ReviewRefundAsync(refund, new ReviewRefundRequest { Approve = true }));

            var manual = new ReviewRefundRequest { Approve = true, RefundedManually = true, ManualReference = "UTR123" };
            await Assert.ThrowsAsync<DomainValidationException>(() => Billing().ReviewRefundAsync(refund, manual));

            await _db.Context.Refunds.Where(r => r.Id == refund)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedAtUtc, DateTime.UtcNow.AddHours(-1)));
            await Assert.ThrowsAsync<DomainValidationException>(() => Billing().ReviewRefundAsync(refund, new ReviewRefundRequest { Approve = true }));
            Assert.Equal(RefundStatus.Processed, (await Billing().ReviewRefundAsync(refund, manual)).Status);
            Assert.Equal(1, _gateway.Refunds);
        }

        // ---- Item 3: cancellation ----

        [Fact]
        public async Task Cancelling_closes_pending_attempts_and_retries_a_serialization_conflict()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            var link = await PayOnlineAsync(parent, invoice);

            // Only the serializable helper retries this failure; outside it, it would surface.
            await Billing(uow => new ConflictOnceAuditLog(uow, _db)).CancelInvoiceAsync(invoice, new CancelInvoiceRequest());

            Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(invoice)).Status);
            Assert.Equal(TransactionStatus.Failed, (await TransactionAsync(link)).Status);
            Assert.Equal(1, await AuditCountAsync("Invoice cancelled"));
        }

        [Fact]
        public async Task Invoice_cancelled_while_a_checkout_is_being_created_gets_no_new_attempt()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            _gateway.OnCreateLink = () => Billing().CancelInvoiceAsync(invoice, new CancelInvoiceRequest());

            await Assert.ThrowsAsync<DomainValidationException>(() => PayOnlineAsync(parent, invoice));

            Assert.False(await _db.Context.PaymentTransactions.AnyAsync(t => t.InvoiceId == invoice));
        }

        [Fact]
        public async Task Cancelling_a_subscription_closes_attempts_keeps_part_payments_and_retries_a_conflict()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000, enrolled: true);
            var child = await _db.Context.Children.AsNoTracking().SingleAsync();
            var subscription = new Subscription
            {
                StudentProfileId = child.StudentProfileId, ChildId = child.Id, StartDate = DateOnly.FromDateTime(DateTime.UtcNow),
                PackagePlan = new PackagePlan { Name = "Monthly", Price = 1000, BillingCycle = BillingCycle.Monthly },
            };
            _db.Context.Add(subscription);
            await _db.Context.SaveChangesAsync();
            await _db.Context.Invoices.Where(i => i.Id == invoice).ExecuteUpdateAsync(s => s.SetProperty(i => i.SubscriptionId, subscription.Id));
            await Billing().RecordPaymentAsync(invoice, new RecordPaymentRequest { Amount = 300 });
            var link = await PayOnlineAsync(parent, invoice);

            await Billing(uow => new ConflictOnceAuditLog(uow, _db)).CancelSubscriptionAsync(subscription.Id);

            var stored = await InvoiceAsync(invoice);
            Assert.Equal(InvoiceStatus.Cancelled, stored.Status); // part-paid ones are cancelled too, as before
            Assert.Equal(300, stored.AmountPaid);
            Assert.Equal(TransactionStatus.Failed, (await TransactionAsync(link)).Status);
            Assert.Equal(1, await AuditCountAsync("subscription_cancelled"));

            // Paid on the closed link anyway: flagged, never added to the cancelled invoice.
            await Billing().SettleGatewayTransactionAsync(link, true, "pay_1", null);
            Assert.Equal(300, (await InvoiceAsync(invoice)).AmountPaid);
            Assert.Equal(1, await AuditCountAsync("\"overpayment\""));
        }

        [Fact]
        public async Task Cash_can_be_rejected_only_while_pending_and_a_conflict_is_retried()
        {
            var (parent, invoice) = await SeedInvoiceAsync(1000);
            async Task<Guid> DeclareCashAsync()
            {
                await Billing().InitiateParentPaymentAsync(parent, invoice, new InitiateParentPaymentRequest { MethodKey = "cash", Amount = 400 });
                return Assert.Single(await Billing().ListPendingCashIntentsAsync()).TransactionId;
            }

            var rejected = await DeclareCashAsync();
            await Billing(uow => new ConflictOnceAuditLog(uow, _db)).RejectCashIntentAsync(rejected, new RejectCashIntentRequest());
            Assert.Equal(1, await AuditCountAsync("cashRejected"));
            await Assert.ThrowsAsync<DomainValidationException>(() => Billing().ConfirmCashIntentAsync(rejected, new ConfirmCashIntentRequest()));

            var confirmed = await DeclareCashAsync();
            await Billing().ConfirmCashIntentAsync(confirmed, new ConfirmCashIntentRequest());
            await Assert.ThrowsAsync<DomainValidationException>(() => Billing().RejectCashIntentAsync(confirmed, new RejectCashIntentRequest()));

            Assert.Equal(TransactionStatus.Success, (await _db.Context.PaymentTransactions.AsNoTracking().SingleAsync(t => t.Id == confirmed)).Status);
            Assert.Equal(400, (await InvoiceAsync(invoice)).AmountPaid);
        }

        // ---- Item 5: stale cash intent ----

        [Fact]
        public async Task Confirming_a_stale_cash_intent_errors_and_really_closes_it()
        {
            var (_, invoice) = await SeedInvoiceAsync(1000);
            await Billing().RecordPaymentAsync(invoice, new RecordPaymentRequest { Amount = 1000 });
            await AssertCashIntentClosesAsync(invoice, "already fully paid");
        }

        [Fact]
        public async Task Cash_intent_cannot_revive_a_cancelled_invoice()
        {
            var (_, invoice) = await SeedInvoiceAsync(1000);
            await Billing().CancelInvoiceAsync(invoice, new CancelInvoiceRequest());
            await AssertCashIntentClosesAsync(invoice, "cancelled");
            Assert.Equal(InvoiceStatus.Cancelled, (await InvoiceAsync(invoice)).Status);
        }

        private async Task AssertCashIntentClosesAsync(Guid invoice, string message)
        {
            var intent = new PaymentTransaction
            {
                InvoiceId = invoice, PaymentAccountId = (await InvoiceAsync(invoice)).PaymentAccountId, Amount = 1000,
                Method = PaymentMethod.Cash, GatewayTransactionId = "CASH-1",
            };
            _db.Context.Add(intent);
            await _db.Context.SaveChangesAsync();

            var error = await Assert.ThrowsAsync<DomainValidationException>(() => Billing().ConfirmCashIntentAsync(intent.Id, new ConfirmCashIntentRequest()));

            Assert.Contains(message, error.Message);
            Assert.Equal(TransactionStatus.Failed, (await TransactionAsync("CASH-1")).Status);
            Assert.Empty(await Billing().ListPendingCashIntentsAsync());
        }

        // ---- Item 4: fee reminders ----

        [Fact]
        public async Task Fee_reminders_go_out_once_per_IST_day_across_restarts_and_catch_up_when_late()
        {
            await SeedInvoiceAsync(1000, enrolled: true);
            int Sent() => _email.Sent.Count(m => m.To == "parent@test.com");
            _email.Sent.Clear();
            var day = DateTime.UtcNow.Date;

            await RemindAsync(day.AddHours(7).AddMinutes(59)); // 13:29 IST
            Assert.Equal(0, Sent());

            await RemindAsync(day.AddHours(12)); // down at 13:30 IST, back at 17:30
            await RemindAsync(day.AddHours(12).AddMinutes(5)); // restarted
            await RemindAsync(day.AddHours(18)); // 23:30 IST
            await RemindAsync(day.AddHours(19)); // 00:30 IST the next day: too early
            Assert.Equal(1, Sent());

            await RemindAsync(day.AddDays(1).AddHours(8));
            Assert.Equal(2, Sent());
        }

        private async Task RemindAsync(DateTime utc)
        {
            // A new job each time: nothing is remembered in memory, as after a restart.
            using var scope = Services().CreateScope();
            await Job().SendPaymentRemindersIfDueAsync(scope.ServiceProvider, utc, default);
        }

        [Fact]
        public async Task Payment_plan_reminders_catch_up_after_downtime_and_run_once_per_IST_day()
        {
            await SeedInvoiceAsync(1000, enrolled: true);
            _email.Sent.Clear();
            var day = DateTime.UtcNow.Date;
            int Sent() => _email.Sent.Count(m => m.To == "parent@test.com");
            Task RunAsync(DateTime utc) => new PaymentPlanReminderBackgroundService(
                Services().GetRequiredService<IServiceScopeFactory>(), NullLogger<PaymentPlanReminderBackgroundService>.Instance).RunCycleAsync(utc, default);
            Task ArmAsync() => _db.Context.Batches.ExecuteUpdateAsync(s => s
                .SetProperty(b => b.PaymentPlanType, BatchPaymentPlanType.DueOnDate)
                .SetProperty(b => b.PaymentDueDate, DateOnly.FromDateTime(day))
                .SetProperty(b => b.PaymentReminderSentAtUtc, (DateTime?)null));

            await ArmAsync();
            await RunAsync(day.AddHours(7)); // 12:30 IST: too early
            Assert.Equal(0, Sent());
            await RunAsync(day.AddHours(12)); // the 08:00 UTC hour was missed
            Assert.Equal(1, Sent());

            await ArmAsync(); // plan corrected the same day: waits for tomorrow
            await RunAsync(day.AddHours(13));
            Assert.Equal(1, Sent());
            await RunAsync(day.AddDays(1).AddHours(8));
            Assert.Equal(2, Sent());

            // Its own date: it must not use up the fee reminders' turn.
            Assert.False(await _db.Context.AppSettings.AnyAsync(s => s.Key == BillingBackgroundService.RemindersLastSentKey));
        }

        [Fact]
        public async Task Staff_hear_about_the_next_instalment_at_10_11_and_12_classes_once_each()
        {
            await SeedInvoiceAsync(1000, enrolled: true);
            await _db.SeedUserAsync("admin@test.com", "x", UserRole.Admin);
            var studentUser = await _db.Context.Users.SingleAsync(u => u.Email == "parent@test.com");
            studentUser.Phone = "9800000001";
            var batch = await _db.Context.Batches.SingleAsync();
            batch.PaymentPlanType = BatchPaymentPlanType.AfterSessions;
            batch.PaymentAfterSessionsCount = 12;
            await _db.Context.SaveChangesAsync();
            var batches = new BatchService(_db.UnitOfWork, new AuditLogService(_db.UnitOfWork, _db.CurrentUser), Notifications(_db.UnitOfWork));
            var held = 0;
            async Task HoldAsync(int upTo)
            {
                for (; held < upTo; held++)
                {
                    var start = DateTime.UtcNow.AddDays(-60 + held);
                    _db.Context.Add(new ClassSession
                    {
                        BatchId = batch.Id, TeacherProfileId = batch.TeacherProfileId, Type = SessionType.Regular, Status = SessionStatus.Completed,
                        ScheduledStartAtUtc = start, ScheduledEndAtUtc = start.AddHours(1),
                    });
                }
                await _db.Context.SaveChangesAsync();
            }
            Task AlertAsync() => new PaymentPlanReminderBackgroundService(
                Services().GetRequiredService<IServiceScopeFactory>(), NullLogger<PaymentPlanReminderBackgroundService>.Instance).AlertStaffAsync(default);
            int Sent() => _email.Sent.Count(m => m.To == "admin@test.com");
            _email.Sent.Clear();

            await HoldAsync(9);
            await AlertAsync();
            Assert.Equal(0, Sent());
            Assert.Empty(await batches.ListInstalmentsDueAsync());

            foreach (var (classes, alerts) in new[] { (10, 1), (11, 2), (12, 3), (13, 3) })
            {
                await HoldAsync(classes);
                await AlertAsync();
                await AlertAsync(); // the hourly job runs again
                Assert.Equal(alerts, Sent());
            }
            Assert.DoesNotContain(_email.Sent, m => m.To == "parent@test.com");

            var due = Assert.Single(await batches.ListInstalmentsDueAsync());
            Assert.Equal((13, 12), (due.CompletedSessions, due.DueAfterSessions));
            Assert.Equal(("Riya K", "9800000001"), (due.Students.Single().ChildName, due.Students.Single().ParentPhone));

            await batches.MarkInstalmentCollectedAsync(batch.Id);
            Assert.Empty(await batches.ListInstalmentsDueAsync());
        }

        [Fact]
        public async Task The_academy_course_list_and_content_boxes_are_added_once_only()
        {
            _db.Context.ResourceFolders.Add(new ResourceFolder { Name = "maths" });
            await _db.Context.SaveChangesAsync();

            await DatabaseInitializer.SeedAceCoursesAsync(_db.Context);
            await DatabaseInitializer.SeedAceContentBoxesAsync(_db.Context);
            await _db.Context.SaveChangesAsync();

            var senior = await _db.Context.Courses.SingleAsync(c => c.Name == "Senior Phonics");
            Assert.Equal((54, 19599m, true), (senior.TotalSessions, senior.Price, senior.IsActive));
            Assert.Equal(16, await _db.Context.Courses.CountAsync());
            // The client confirmed the open answers on 2026-12-27: every course is open, and classes are 30 minutes.
            Assert.True(await _db.Context.Courses.AllAsync(c => c.IsActive && c.Price > 0 && c.DurationMinutes == 30));
            Assert.Equal(6, await _db.Context.ResourceFolders.CountAsync());

            // The academy deletes one of each; the next restart must not bring them back.
            _db.Context.Courses.RemoveRange(_db.Context.Courses);
            _db.Context.ResourceFolders.RemoveRange(_db.Context.ResourceFolders);
            await _db.Context.SaveChangesAsync();
            await DatabaseInitializer.SeedAceCoursesAsync(_db.Context);
            await DatabaseInitializer.SeedAceContentBoxesAsync(_db.Context);
            await _db.Context.SaveChangesAsync();
            Assert.Equal(0, await _db.Context.Courses.CountAsync());
            Assert.Equal(0, await _db.Context.ResourceFolders.CountAsync());
        }

        // ---- Plumbing ----

        /// <summary>A service on its own session, like each web request gets.</summary>
        private BillingService Billing(Func<IUnitOfWork, IAuditLogService>? audit = null) => Billing(_db.CreateConcurrentSession().UnitOfWork, audit);

        private BillingService Billing(IUnitOfWork uow, Func<IUnitOfWork, IAuditLogService>? audit = null) =>
            new(uow, audit?.Invoke(uow) ?? new AuditLogService(uow, _db.CurrentUser), _gateway, Notifications(uow), _db.CurrentUser,
                new FakeBulkFileReader(), new FakeInvoicePdfGenerator());

        private NotificationService Notifications(IUnitOfWork uow) =>
            new(uow, _email, new EmailTemplateService(uow, new AuditLogService(uow, _db.CurrentUser), new MemoryCache(new MemoryCacheOptions())),
                NullLogger<NotificationService>.Instance);

        private ServiceProvider Services() => new ServiceCollection()
            .AddScoped(_ => _db.CreateConcurrentSession().UnitOfWork)
            .AddScoped<IPaymentGateway>(_ => _gateway)
            .AddScoped<INotificationService>(sp => Notifications(sp.GetRequiredService<IUnitOfWork>()))
            .AddScoped<IBillingService>(sp => Billing(sp.GetRequiredService<IUnitOfWork>()))
            .BuildServiceProvider();

        private BillingBackgroundService Job() =>
            new(Services().GetRequiredService<IServiceScopeFactory>(), NullLogger<BillingBackgroundService>.Instance);

        private static SimulatedPaymentGateway Simulated(string environment) =>
            new(new ConfigurationBuilder().Build(), NullLogger<SimulatedPaymentGateway>.Instance, new FakeEnvironment { EnvironmentName = environment });

        private PaymentGatewayDispatcher Dispatcher(RecordingHttp http, string environment) => new(
            _db.UnitOfWork,
            [
                new RazorpayGateway(http, NullLogger<RazorpayGateway>.Instance, _db.UnitOfWork),
                new CashfreeGateway(http, NullLogger<CashfreeGateway>.Instance, _db.UnitOfWork),
            ],
            Simulated(environment),
            NullLogger<PaymentGatewayDispatcher>.Instance);

        private async Task EnableGatewaysAsync()
        {
            _db.Context.AddRange(
                new Integration { Key = "razorpay", Name = "Razorpay", Category = IntegrationCategory.PaymentGateway, IsEnabled = true, ConfigJson = "{\"keyId\":\"k\",\"keySecret\":\"s\"}" },
                new Integration { Key = "cashfree", Name = "Cashfree", Category = IntegrationCategory.PaymentGateway, IsEnabled = true, ConfigJson = "{\"appId\":\"a\",\"secretKey\":\"s\"}" });
            await _db.Context.SaveChangesAsync();
        }

        private async Task<(Guid StudentUserId, Guid InvoiceId)> SeedInvoiceAsync(decimal amount, bool enrolled = false)
        {
            var user = await _db.SeedUserAsync("parent@test.com", "x");
            var parent = new StudentProfile { UserId = user.Id };
            _db.Context.AddRange(parent,
                new PaymentAccount { Name = "P", DepartmentId = WellKnownDepartments.Phonics, GatewayProvider = "razorpay", GatewayAccountRef = "p" });
            if (enrolled)
            {
                var teacher = new TeacherProfile { UserId = (await _db.SeedUserAsync("teacher@test.com", "x", UserRole.Teacher)).Id };
                var course = new Course
                {
                    CourseCategory = new CourseCategory { Name = "Cat", DepartmentId = WellKnownDepartments.Phonics },
                    Name = "Course", Type = CourseType.Group, DurationMinutes = 45, Price = 100, TotalSessions = 1, DepartmentId = WellKnownDepartments.Phonics,
                };
                _db.Context.Add(new BatchEnrollment
                {
                    Batch = new Batch { Course = course, TeacherProfile = teacher, Name = "Batch", Capacity = 5 },
                    Child = new Child { StudentProfile = parent, FirstName = "Riya", LastName = "K" },
                });
            }
            await _db.Context.SaveChangesAsync();

            var invoice = await Billing().CreateInvoiceAsync(new CreateInvoiceRequest
            {
                StudentProfileId = parent.Id, DepartmentId = WellKnownDepartments.Phonics, Amount = amount,
                DueDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)),
            });
            return (user.Id, invoice.Id);
        }

        private async Task<string> PayOnlineAsync(Guid parent, Guid invoice, decimal? amount = null) =>
            (await Billing().InitiateParentPaymentAsync(parent, invoice, new InitiateParentPaymentRequest { MethodKey = "razorpay", Amount = amount })).GatewayReference!;

        [Fact]
        public async Task Refund_carries_the_currency_of_the_payment_it_refunds()
        {
            var id = await SeedRefundAsync(PaymentMethod.Cash);
            Assert.Equal("INR", (await Billing().ListRefundsAsync()).Single(r => r.Id == id).Currency);

            var transaction = await _db.Context.PaymentTransactions.SingleAsync();
            transaction.Currency = "AED";
            await _db.Context.SaveChangesAsync();
            _db.Context.ChangeTracker.Clear();

            var listed = (await Billing().ListRefundsAsync()).Single(r => r.Id == id);
            Assert.Equal("AED", listed.Currency);
            Assert.Contains("\"currency\":\"AED\"", System.Text.Json.JsonSerializer.Serialize(
                listed, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        }

        private async Task<Guid> SeedRefundAsync(PaymentMethod method)
        {
            var (_, invoice) = await SeedInvoiceAsync(1000);
            await Billing().RecordPaymentAsync(invoice, new RecordPaymentRequest { Amount = 1000, Method = method });
            var transaction = await _db.Context.PaymentTransactions.AsNoTracking().SingleAsync();
            return (await Billing().RequestRefundAsync(new RequestRefundRequest { PaymentTransactionId = transaction.Id, Amount = 250, Reason = "Left" })).Id;
        }

        private Task<Invoice> InvoiceAsync(Guid id) => _db.Context.Invoices.AsNoTracking().SingleAsync(i => i.Id == id);

        private Task<Refund> RefundAsync(Guid id) => _db.Context.Refunds.AsNoTracking().SingleAsync(r => r.Id == id);

        private Task<PaymentTransaction> TransactionAsync(string reference) =>
            _db.Context.PaymentTransactions.AsNoTracking().SingleAsync(t => t.GatewayTransactionId!.StartsWith(reference));

        private Task<int> AuditCountAsync(string text) =>
            _db.Context.AuditLogs.AsNoTracking().CountAsync(a => a.ChangesJson != null && a.ChangesJson.Contains(text));

        /// <summary>Like a real provider: every link gets its own reference.</summary>
        private sealed class UniqueLinkGateway : IPaymentGateway
        {
            private int _links;

            public HashSet<string> Paid { get; } = [];
            public List<string> Polled { get; } = [];
            public string? Blocker { get; set; }
            public Exception? RefundFailure { get; set; }
            public int Refunds { get; private set; }
            public Func<Task>? OnCreateLink { get; set; }

            public async Task<PaymentLinkResult> CreatePaymentLinkAsync(Invoice invoice, PaymentAccount account, string? preferredMethodKey = null, decimal? amount = null, CancellationToken cancellationToken = default)
            {
                if (OnCreateLink is not null) await OnCreateLink();
                return new PaymentLinkResult { Url = "https://pay.test", GatewayReference = $"plink_{++_links}" };
            }

            public Task<string?> GetRefundBlockerAsync(PaymentTransaction transaction, CancellationToken cancellationToken = default) => Task.FromResult(Blocker);

            public Task<RefundResult> RefundAsync(PaymentTransaction transaction, PaymentAccount account, decimal amount, CancellationToken cancellationToken = default)
            {
                Refunds++;
                return RefundFailure is null ? Task.FromResult(new RefundResult { GatewayRefundId = "rfnd_1" }) : throw RefundFailure;
            }

            public Task<GatewayPaymentStatus> GetPaymentStatusAsync(string gatewayReference, CancellationToken cancellationToken = default)
            {
                Polled.Add(gatewayReference);
                return Task.FromResult(new GatewayPaymentStatus
                {
                    State = Paid.Contains(gatewayReference) ? GatewayPaymentState.Paid : GatewayPaymentState.Pending,
                    PaymentId = $"pay_{gatewayReference}",
                });
            }

            public Task<InlineCheckoutResult> CreateInlineCheckoutAsync(Invoice invoice, PaymentAccount account, string methodKey, InlinePayerInfo payer, decimal? amount = null, CancellationToken cancellationToken = default) =>
                Task.FromResult(new InlineCheckoutResult { OrderId = $"order_{++_links}" });

            public Task<bool> VerifyInlineCheckoutAsync(string orderReference, string gatewayPaymentId, string signature, CancellationToken cancellationToken = default) =>
                Task.FromResult(signature == "valid");

            public Task<bool> IsMethodConfiguredAsync(string integrationKey, CancellationToken cancellationToken = default) => Task.FromResult(true);
        }

        /// <summary>Answers every gateway call locally and records the address; nothing leaves the machine.</summary>
        private sealed class RecordingHttp : HttpMessageHandler, IHttpClientFactory
        {
            public List<string> Urls { get; } = [];

            public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Urls.Add(request.RequestUri!.ToString());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":\"rfnd_1\",\"cf_refund_id\":\"cf_1\"}", Encoding.UTF8, "application/json"),
                });
            }
        }

        private sealed class FakeEnvironment : IHostEnvironment
        {
            public string EnvironmentName { get; set; } = "";
            public string ApplicationName { get; set; } = "test";
            public string ContentRootPath { get; set; } = "";
            public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        }

        /// <summary>Fails the first write the way PostgreSQL does when two transactions collide.</summary>
        private sealed class ConflictOnceAuditLog(IUnitOfWork unitOfWork, TestDatabase db) : IAuditLogService
        {
            private readonly AuditLogService _inner = new(unitOfWork, db.CurrentUser);
            private bool _failed;

            public Task StageAsync(AuditAction action, string entityName, string? entityId = null, string? changesJson = null, CancellationToken cancellationToken = default)
            {
                if (!_failed)
                {
                    _failed = true;
                    throw new FakeSerializationFailure();
                }

                return _inner.StageAsync(action, entityName, entityId, changesJson, cancellationToken);
            }

            public Task<application.Dto.Common.PagedResult<application.Dto.Audit.AuditLogDto>> ListAsync(
                string? entityName, AuditAction? action, int page, int pageSize, Guid? restrictToActorId = null, CancellationToken cancellationToken = default) =>
                _inner.ListAsync(entityName, action, page, pageSize, restrictToActorId, cancellationToken);
        }
    }
}
