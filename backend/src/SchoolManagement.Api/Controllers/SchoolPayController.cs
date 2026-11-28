using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SchoolManagement.Application.Authorization;
using SchoolManagement.Application.Administration;
using SchoolManagement.Application.Finance;
using SchoolManagement.Infrastructure.Persistence;
using SchoolManagement.Api.Services;
using System.Net.Http.Headers;

namespace SchoolManagement.Api.Controllers;

[ApiController]
[Route("api/schoolpay")]
[Authorize(Policy = AuthorizationPolicies.FinanceOperations)]
public sealed class SchoolPayController(
    ISchoolPayService schoolPay,
    SchoolPayConnectionStore schoolPayConnections,
    IHttpClientFactory httpClientFactory,
    SchoolManagementDbContext db,
    InstitutionSettingsService institutionSettings) : ControllerBase
{

    [HttpGet("configuration")]
    public async Task<IActionResult> GetConfiguration(CancellationToken ct) => Ok(await schoolPayConnections.GetStatusAsync(ct));

    [HttpPost("connect")]
    public async Task<IActionResult> Connect([FromBody] SchoolPayConnectRequest request, CancellationToken ct)
    {
        var schoolCode = request.SchoolCode?.Trim();
        var password = request.ApiPassword;
        var baseUrl = (request.Environment ?? "production").Trim().ToLowerInvariant() switch
        {
            "production" => "https://schoolpay.co.ug/paymentapi",
            "uat" => "https://schoolpaytest.servicecops.com/uatpaymentapi",
            _ => null
        };
        if (string.IsNullOrWhiteSpace(schoolCode) || !schoolCode.All(char.IsDigit)) return BadRequest(new { message = "Enter the numeric SchoolPay school code." });
        if (string.IsNullOrWhiteSpace(password) || password.Length > 500) return BadRequest(new { message = "Enter the SchoolPay transactions API password." });
        if (baseUrl is null) return BadRequest(new { message = "Choose a supported SchoolPay environment." });

        await schoolPayConnections.SavePendingAsync(schoolCode, password, baseUrl, ct);
        try
        {
            var localDate = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3)).ToString("yyyy-MM-dd");
            var hash = SchoolPaySyncHash.Compute(schoolCode, localDate, password);
            var url = $"{baseUrl}/AndroidRS/SyncSchoolTransactions/{schoolCode}/{localDate}/{hash}";
            var client = httpClientFactory.CreateClient(nameof(SchoolPayController));
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"SchoolPay returned HTTP {(int)response.StatusCode}.");
            using var payload = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (!payload.RootElement.TryGetProperty("returnCode", out var returnCode) || !int.TryParse(returnCode.ToString(), out var code) || code != 0)
            {
                var message = payload.RootElement.TryGetProperty("returnMessage", out var returnMessage) ? returnMessage.ToString() : "SchoolPay did not accept the connection credentials.";
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "SchoolPay did not accept the connection credentials." : message);
            }
            await schoolPayConnections.SetTestResultAsync(true, null, ct);
            return Ok(await schoolPayConnections.GetStatusAsync(ct));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            const string message = "SchoolPay connection timed out. Check the network and credentials.";
            await schoolPayConnections.SetTestResultAsync(false, message, CancellationToken.None);
            return StatusCode(StatusCodes.Status504GatewayTimeout, new { message, status = await schoolPayConnections.GetStatusAsync(CancellationToken.None) });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        {
            var message = ex is HttpRequestException ? "Could not reach SchoolPay. Check internet access and try again." : ex.Message;
            await schoolPayConnections.SetTestResultAsync(false, message, CancellationToken.None);
            return BadRequest(new { message, status = await schoolPayConnections.GetStatusAsync(CancellationToken.None) });
        }
    }

    [HttpPost("webhook")]
    [AllowAnonymous]
    public async Task<IActionResult> ReceiveNotification([FromBody] SchoolPayWebhookRequest request, CancellationToken cancellationToken)
    {
        if (request?.Payment is null) return BadRequest("SchoolPay payment payload is required.");
        if (!string.Equals(request.Type, "SCHOOL_FEES", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(request.Type, "OTHER_FEES", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Unsupported SchoolPay webhook payment type.");

        var payment = request.Payment;
        var systemCurrency = (await institutionSettings.GetSystemCurrencyAsync(cancellationToken)).Code;
        if (string.IsNullOrWhiteSpace(payment.SchoolPayReceiptNumber))
            return BadRequest("SchoolPay receipt number is required.");
        if (string.IsNullOrWhiteSpace(payment.SourceChannelTransactionId))
            return BadRequest("SchoolPay source transaction ID is required.");
        if (string.IsNullOrWhiteSpace(payment.SourcePaymentChannel))
            return BadRequest("SchoolPay source payment channel is required.");
        if (payment.Amount <= 0) return BadRequest("Payment amount must be greater than zero.");

        var credentials = await schoolPayConnections.GetCredentialsAsync(cancellationToken);
        if (credentials is null || !credentials.Enabled)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "SchoolPay processing is not connected.");
        if (!SchoolPayWebhookSignatureValidator.IsValid(request.Signature, credentials.ApiPassword, payment.SchoolPayReceiptNumber))
            return Unauthorized("SchoolPay webhook signature is invalid or not configured.");

        if (!string.Equals(payment.TransactionCompletionStatus, "Completed", StringComparison.OrdinalIgnoreCase))
            return Ok(new { status = "Ignored", reason = "SchoolPay transaction is not completed." });

        var paymentCode = payment.StudentPaymentCode?.Trim();
        var registrationNumber = payment.StudentRegistrationNumber?.Trim();
        if (string.IsNullOrWhiteSpace(paymentCode) && string.IsNullOrWhiteSpace(registrationNumber))
            return BadRequest("SchoolPay student payment code or registration number is required.");

        var matchedStudents = await db.Students.IgnoreQueryFilters()
            .Where(x => !x.IsArchived &&
                ((!string.IsNullOrWhiteSpace(paymentCode) && x.StudentNumber == paymentCode) ||
                 (!string.IsNullOrWhiteSpace(registrationNumber) && x.StudentNumber == registrationNumber)))
            .Take(2)
            .ToListAsync(cancellationToken);
        if (matchedStudents.Count != 1)
            return UnprocessableEntity("SchoolPay student payment code/registration number must match exactly one active SMIS student.");

        var student = matchedStudents[0];
        try
        {
            var notification = await schoolPay.ProcessNotificationAsync(
                payment.SchoolPayReceiptNumber,
                payment.SchoolPayReceiptNumber,
                student.Id,
                null,
                payment.Amount,
                systemCurrency,
                null,
                payment.StudentName,
                payment.SourcePaymentChannel,
                JsonSerializer.Serialize(request),
                cancellationToken,
                payment.SourceChannelTransactionId,
                payment.TransactionCompletionStatus);

            return Ok(new
            {
                notification.ExternalReference,
                notification.SchoolPayReference,
                notification.ProviderTransactionId,
                notification.Channel,
                notification.ProviderStatus,
                notification.Status,
                notification.ProcessedAt
            });
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("already fully paid", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(ex.Message);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    [HttpGet("notifications/{externalReference}")]
    public async Task<IActionResult> GetNotification(string externalReference, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(externalReference)) return BadRequest("External reference is required.");
        var notification = await schoolPay.GetNotificationAsync(externalReference, cancellationToken);
        if (notification is null) return NotFound();
        return Ok(new
        {
            notification.ExternalReference,
            notification.SchoolPayReference,
            notification.ProviderTransactionId,
            notification.Channel,
            notification.ProviderStatus,
            notification.StudentId,
            notification.StudentInvoiceId,
            notification.Amount,
            notification.Currency,
            notification.Status,
            notification.ReceivedAt,
            notification.ProcessedAt,
            notification.ErrorMessage
        });
    }

    [HttpGet("notifications")]
    public async Task<IActionResult> GetNotifications(CancellationToken cancellationToken)
    {
        var notifications = await schoolPay.GetNotificationsAsync(cancellationToken);
        return Ok(notifications.Select(n => new
        {
            n.ExternalReference,
            n.SchoolPayReference,
            n.ProviderTransactionId,
            n.Channel,
            n.ProviderStatus,
            n.StudentId,
            n.StudentInvoiceId,
            n.Amount,
            n.Currency,
            n.Status,
            n.ReceivedAt,
            n.ProcessedAt,
            n.ErrorMessage
        }));
    }
}

public sealed record SchoolPayWebhookRequest(
    string? Signature,
    string? Type,
    SchoolPayWebhookPayment? Payment);

public sealed record SchoolPayWebhookPayment(
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal Amount,
    string? SchoolPayReceiptNumber,
    string? SourceChannelTransactionId,
    string? SourcePaymentChannel,
    string? StudentPaymentCode,
    string? StudentRegistrationNumber,
    string? StudentName,
    string? TransactionCompletionStatus);

public sealed record SchoolPayConnectRequest(string? SchoolCode, string? ApiPassword, string? Environment);
