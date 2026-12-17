using System.Globalization;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Payments;
using RetailFlow.Returns;
using RetailFlow.Sales;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Returns;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.StoreEdge.LocalApi;

internal sealed record ReturnableLine(
    int Number, string Product, string Description, string Unit, decimal Quantity, decimal UnitPrice, decimal Net, decimal Returned, decimal Returnable);

internal sealed record ReturnablePayment(int Index, string Method, decimal Amount, decimal Refunded, string? AcquirerNsu);

/// <summary>A sale as the counter sees it when a customer brings something back: what can still come back, and how it was paid.</summary>
internal sealed record ReturnableSale(
    Guid SaleId,
    string TransactionKey,
    string Register,
    long Sequence,
    DateOnly BusinessDate,
    DateTimeOffset? CompletedAt,
    decimal Total,
    string? AccessKey,
    IReadOnlyList<ReturnableLine> Lines,
    IReadOnlyList<ReturnablePayment> Payments,
    int RegretWindowDays,
    decimal ApprovalLimit,
    ReturnStoreAddress Store);

/// <summary>The store's own city, so the till can prefill the consumer's address on the return NF-e.</summary>
internal sealed record ReturnStoreAddress(string City, int CityCode, string State);

internal sealed record ReturnPreviewItem(int SaleLine, string Product, decimal Quantity, decimal Refund);

internal sealed record ReturnPreviewShare(int PaymentIndex, string Method, decimal Amount, bool NeedsAcquirer);

/// <summary>What a return would refund, and to which tenders - nothing written.</summary>
internal sealed record ReturnPreview(decimal Total, IReadOnlyList<ReturnPreviewItem> Items, IReadOnlyList<ReturnPreviewShare> Refunds);

internal sealed record TefRefundBody(Guid Key, Guid SaleId, int PaymentIndex, decimal Amount);

/// <summary>
/// What the till needs before it posts a return: the sale found from the receipt in the
/// customer's hand, the refund plan the rules will produce, and the card or Pix refund done
/// at the acquirer against the original capture. The return itself is still written by
/// <see cref="ReturnDesk"/> - this only reads, and asks the acquirer.
/// </summary>
internal sealed class ReturnCounter(
    EdgeSales sales,
    EdgeReturns returns,
    EdgeCatalog catalog,
    ReturnDesk desk,
    TefAdapter tef,
    LocalDatabase db,
    ReturnSettings settings,
    FiscalSettings fiscal,
    TimeProvider time)
{
    /// <summary>
    /// The sale by the NFC-e's access key (44 digits, as the QR Code or the receipt print it)
    /// or by its number on the receipt - the full transaction key, or just register and
    /// sequence (the most recent such sale).
    /// </summary>
    public async Task<IResult> LookupAsync(string? q, CancellationToken ct)
    {
        var saleId = await FindSaleIdAsync(q ?? string.Empty, ct);
        if (saleId is null && IssuerOf(q) is { } issuer && issuer != fiscal.Cnpj)
        {
            // The access key names the issuer: a receipt of another establishment is said so,
            // not "not found" - the counter cannot take it back (stock and fiscal belong there).
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "returns.other_store",
                detail: $"The receipt was issued by CNPJ {issuer}, not this store ({fiscal.Cnpj}). Return it at that store, or through the back office.");
        }

        if (saleId is null || await sales.GetAsync(saleId.Value, ct) is not { } sale)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "returns.sale_not_found",
                detail: "No sale of this store's Edge matches. A sale from another store, or older than this Edge, is returned through the back office.");
        }

        if (sale.Status != SaleStatus.Completed)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "returns.sale_not_completed",
                detail: $"This sale is {sale.Status}; only a completed sale can be returned.");
        }

        var history = await returns.HistoryAsync(sale.Id.Value, ct);
        var lines = sale.Lines.Where(l => !l.Cancelled).Select(l =>
        {
            var product = catalog.Product(l.Product.Value);
            var returned = history.Returned(l.Number);
            return new ReturnableLine(l.Number, l.Product.Value, product?.Description ?? l.Product.Value, product?.Unit ?? "UN",
                l.Quantity.Value, l.UnitPrice.Value, l.Net.Amount, returned, l.Quantity.Value - returned);
        }).ToList();

        var payments = sale.Payments.Select((p, i) =>
        {
            var paid = p.Method == PaymentMethod.Cash ? p.Amount.Amount - sale.Change.Amount : p.Amount.Amount;
            return new ReturnablePayment(i, TenderCodes.Of(p.Method), paid, history.Refunded(i), p.Tef?.AcquirerNsu);
        }).ToList();

        return Results.Ok(new ReturnableSale(
            sale.Id.Value, sale.Key.ToString(), sale.Register.Value, sale.Sequence, sale.BusinessDate.Value, sale.CompletedAt, sale.Total.Amount,
            await AccessKeyOfAsync(sale.Id.Value, ct), lines, payments, settings.RegretWindowDays, settings.ApprovalLimit,
            new ReturnStoreAddress(fiscal.City, fiscal.CityCode, fiscal.State)));
    }

    /// <summary>The return checked by the same rules as the real one, with the refund plan it would produce. Nothing is written.</summary>
    public async Task<IResult> PreviewAsync(ReturnRequest body, CancellationToken ct)
    {
        if (body is null || body.SaleId == Guid.Empty || body.Items is not { Count: > 0 })
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "returns.malformed");
        }

        var (counted, failure) = await desk.CountAsync(body, exchangeId: null, time.GetUtcNow(), ct);
        if (counted is null) return Results.Problem(statusCode: failure!.Status, title: failure.Title, detail: failure.Detail);

        var completed = counted.Return;
        return Results.Ok(new ReturnPreview(
            completed.Total.Amount,
            [.. completed.Items.Select(i => new ReturnPreviewItem(i.SaleLine, i.Product.Value, i.Quantity.Value, i.Refund.Amount))],
            [.. completed.RefundPlan().Select(s => new ReturnPreviewShare(s.PaymentIndex, TenderCodes.Of(s.Method), s.Amount.Amount, s.Tef is not null))]));
    }

    /// <summary>
    /// A card or Pix refund against the sale's original capture. Idempotent by the till's
    /// key. Unreachable or refused, the till posts the return with the share not confirmed:
    /// the customer is told the refund is owed, and the cloud keeps it open.
    /// </summary>
    public async Task<IResult> RefundAsync(TefRefundBody body, CancellationToken ct)
    {
        if (body is null || body.Key == Guid.Empty || body.Amount <= 0m)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "tef.malformed");
        }

        if (await sales.GetAsync(body.SaleId, ct) is not { } sale || body.PaymentIndex < 0 || body.PaymentIndex >= sale.Payments.Count)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "tef.payment_not_found");
        }

        var payment = sale.Payments[body.PaymentIndex];
        if (payment.Tef is not { } original || body.Amount > payment.Amount.Amount)
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "tef.not_refundable",
                detail: "Only a card or Pix payment is refunded at the acquirer, up to what it captured.");
        }

        try
        {
            var reference = await tef.RefundAsync(new TefRefundRequest(
                IdempotencyKey.From(body.Key), new Money(body.Amount, Currency.BRL), TenderCodes.Of(payment.Method), original), ct);
            return Results.Ok(reference);
        }
        catch (TefDeclinedException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "tef.declined", detail: ex.Message);
        }
        catch (TefUnavailableException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "tef.unavailable", detail: ex.Message);
        }
    }

    /// <summary>The issuer's CNPJ inside a 44-digit access key (digits 7 to 20), or null when <paramref name="q"/> is not a key.</summary>
    internal static string? IssuerOf(string? q)
    {
        var text = (q ?? string.Empty).Trim();
        if (!text.All(c => char.IsAsciiDigit(c) || c == ' ')) return null;
        var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
        return digits.Length == 44 ? digits.Substring(6, 14) : null;
    }

    private async Task<Guid?> FindSaleIdAsync(string q, CancellationToken ct)
    {
        var text = q.Trim();
        var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.CreateCommand();

        if (digits.Length == 44 && text.All(c => char.IsAsciiDigit(c) || c == ' '))
        {
            command.CommandText = "SELECT sale_id FROM fiscal_documents WHERE access_key = $k LIMIT 1";
            command.Parameters.AddWithValue("$k", digits);
        }
        else
        {
            // "store/date/register/sequence" as printed, or a short "register/sequence" / "register-sequence".
            var parts = text.Split(['/', '-', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || !long.TryParse(parts[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)) return null;
            var register = text.Contains('/', StringComparison.Ordinal) && text.Count(c => c == '/') >= 3
                ? text.Split('/')[^2].Trim()
                : parts[^2];
            command.CommandText = "SELECT id FROM sales_sales WHERE register = $r COLLATE NOCASE AND sequence = $s ORDER BY business_date DESC LIMIT 1";
            command.Parameters.AddWithValue("$r", register);
            command.Parameters.AddWithValue("$s", sequence);
        }

        return await command.ExecuteScalarAsync(ct) is string id && Guid.TryParse(id, out var saleId) ? saleId : null;
    }

    private async Task<string?> AccessKeyOfAsync(Guid saleId, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT access_key FROM fiscal_documents WHERE sale_id = $s AND superseded_by IS NULL ORDER BY issued_at DESC LIMIT 1";
        command.Parameters.AddWithValue("$s", saleId.ToString());
        return await command.ExecuteScalarAsync(ct) as string;
    }
}
