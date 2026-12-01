using Microsoft.EntityFrameworkCore;
using Sompriti.Erp.Application.Billing;
using Sompriti.Erp.Application.Common;
using Sompriti.Erp.Application.MasterData;
using Sompriti.Erp.Application.Settings;
using Sompriti.Erp.Application.Stock;
using Sompriti.Erp.Domain.Common;
using Sompriti.Erp.Domain.Entities;
using Sompriti.Erp.Domain.Enums;
using Sompriti.Erp.Domain.Rules;

namespace Sompriti.Erp.Application.Orders;

/// <summary>
/// Shared purchase/sales order logic: draft editing, finalize, void, payments, detail and list.
/// Stock direction and party type are supplied by the concrete service.
/// </summary>
public abstract class OrderService<TOrder, TLine, TPayment, TParty>(
    IAppDbContext db, ICurrentUser user, StockService stock, ISmsSender sms, IOrderPdfRenderer pdf, SmsCreditService credits, TimeProvider clock)
    where TOrder : OrderHeader, new()
    where TLine : OrderLine, new()
    where TPayment : OrderPayment, new()
    where TParty : PartyEntity
{
    protected readonly IAppDbContext Db = db;
    protected readonly ICurrentUser User = user;

    protected abstract TransactionType Type { get; }
    protected abstract string OrderTable { get; }
    protected abstract string Label { get; }      // "Purchase order"
    protected abstract string PartyLabel { get; } // "Supplier"
    /// <summary>For USER role: the linked party uuid for this order type, or null if not linked.</summary>
    protected abstract Guid? LinkedPartyUuid { get; }
    protected abstract decimal DefaultPrice(Product product);
    /// <summary>Extra validation when a draft is saved (sales checks available stock).</summary>
    protected virtual Task ValidateDraftLinesAsync(IReadOnlyList<TLine> lines, CancellationToken ct) => Task.CompletedTask;

    private DbSet<TOrder> Orders => Db.Set<TOrder>();
    private DbSet<TLine> Lines => Db.Set<TLine>();
    private DbSet<TPayment> Payments => Db.Set<TPayment>();
    private DbSet<TParty> Parties => Db.Set<TParty>();

    private DateOnly Today => BusinessClock.Today(clock.GetUtcNow());

    // ================================================================== reads

    /// <summary>Base query limited to what the current user may see.</summary>
    private IQueryable<TOrder> Visible()
    {
        var q = Orders.AsNoTracking().Where(o => o.Status == RecordStatus.Active);
        if (User.Role == Role.User)
        {
            var linked = LinkedPartyUuid;
            if (linked is null) return q.Where(o => false);
            q = q.Where(o => o.PartyUuid == linked.Value);
        }
        return q;
    }

    public async Task<PagedResult<OrderListItemDto>> ListAsync(OrderListQuery q, CancellationToken ct)
    {
        var orders = Visible();
        if (q.PostingStatus is { } ps) orders = orders.Where(o => o.PostingStatus == ps);
        if (q.FromDate is { } from) orders = orders.Where(o => o.OrderDate >= from);
        if (q.ToDate is { } to) orders = orders.Where(o => o.OrderDate <= to);
        if (q.PartyUuid is { } pid) orders = orders.Where(o => o.PartyUuid == pid);
        if (q.CompanyUuid is { } cid) orders = orders.Where(o => o.CompanyUuid == cid);
        if (q.DueOnly) orders = orders.Where(o => o.PostingStatus == PostingStatus.Final && o.TotalAmount > o.TotalPaidAmount);
        if (q.OpeningDue is { } od) orders = orders.Where(o => o.IsOpeningDue == od);

        var query = from o in orders
                    join c in Db.Companies.AsNoTracking() on o.CompanyUuid equals c.Uuid
                    join p in Parties.AsNoTracking() on o.PartyUuid equals p.Uuid
                    select new { o, c, p };

        if (q.Term is { } t)
        {
            var term = t.ToLower();
            query = query.Where(x => x.o.OrderNumber!.Contains(term) || x.p.Name.ToLower().Contains(term) || x.p.Code!.Contains(term));
        }

        var desc = q.Sort?.StartsWith('-') ?? true;
        query = (q.Sort?.TrimStart('-')) switch
        {
            "orderNumber" => desc ? query.OrderByDescending(x => x.o.OrderNumber) : query.OrderBy(x => x.o.OrderNumber),
            "totalAmount" => desc ? query.OrderByDescending(x => x.o.TotalAmount) : query.OrderBy(x => x.o.TotalAmount),
            "partyName" => desc ? query.OrderByDescending(x => x.p.Name) : query.OrderBy(x => x.p.Name),
            "orderDate" => desc ? query.OrderByDescending(x => x.o.OrderDate).ThenByDescending(x => x.o.CreatedDate)
                                : query.OrderBy(x => x.o.OrderDate).ThenBy(x => x.o.CreatedDate),
            _ => query.OrderByDescending(x => x.o.OrderDate).ThenByDescending(x => x.o.CreatedDate)
        };

        return await query.ToPagedAsync(q, x => new OrderListItemDto(x.o.Uuid, x.o.TransactionType, x.o.OrderNumber!, x.o.OrderDate,
            x.c.Uuid, x.c.CompanyName, x.p.Uuid, x.p.Name, x.p.Code!, x.o.PaymentType, x.o.PostingStatus,
            x.o.TotalAmount, x.o.TotalPaidAmount, x.o.TotalAmount - x.o.TotalPaidAmount,
            x.o.CreatedDate, x.o.CreatedByUserName, x.o.Revision, x.o.IsOpeningDue), ct);
    }

    public async Task<OrderDetailDto> GetAsync(Guid id, CancellationToken ct)
    {
        var o = (await Visible().FirstOrDefaultAsync(x => x.Uuid == id, ct)).OrNotFound(Label);
        var company = await Db.Companies.AsNoTracking().FirstAsync(c => c.Uuid == o.CompanyUuid, ct);
        var party = await Parties.AsNoTracking().FirstAsync(p => p.Uuid == o.PartyUuid, ct);

        var lines = await (from l in Lines.AsNoTracking()
                           join p in Db.Products.AsNoTracking() on l.ProductUuid equals p.Uuid
                           where l.OrderUuid == id && l.Status == RecordStatus.Active
                           orderby l.LineNumber
                           select new OrderLineDto(l.Uuid, l.LineNumber, l.ProductUuid, p.ProductCode, p.ProductName, l.QuantityType,
                               l.BoxQuantity, l.UnitQuantity, l.UnitPerBoxSnapshot, l.TotalQuantity, l.PerUnitPrice, l.PerBoxPrice,
                               l.TotalPrice,
                               // A box line's total is in whatever the box holds, so the unit comes from the product.
                               p.Uom == Uom.Box ? (p.SecondaryUom ?? Uom.Pcs) : p.Uom)).ToListAsync(ct);

        var payments = await Payments.AsNoTracking()
            .Where(p => p.OrderUuid == id && p.Status == RecordStatus.Active)
            .OrderBy(p => p.PaymentDate).ThenBy(p => p.CreatedDate)
            .Select(p => new OrderPaymentDto(p.Uuid, p.PaymentDate, p.PaymentAmount, p.PaymentMethod, p.PaymentNote, p.CreatedDate, p.CreatedByUserName))
            .ToListAsync(ct);

        var smsSettings = await BusinessSettingsService.SmsAsync(Db, ct);
        var smsBlocked = SmsRules.BlockedReason(smsSettings.SmsEnabled, party.SmsEnabled, Type);
        // Prepaid SMS: an empty balance also stops the SMS (staff see why; a customer's own view skips the check).
        if (smsBlocked is null && o.SendSms && o.PostingStatus != PostingStatus.Void && User.Role != Role.User)
            smsBlocked = await credits.ShortageReasonAsync(Db, o.TenantUuid, ct);

        // Everything else the party owes right now: the dues of all their other FINAL orders and
        // previous dues, whatever their dates. With this order's own due it makes the party's whole
        // balance - the same figure on every order of theirs printed on the same day, and the same
        // "due" as in their SMS and the customer/supplier report (which also count FINAL orders).
        decimal? previousDue = null, accountTotal = null, accountPaid = null;
        if (o.PostingStatus != PostingStatus.Void)
        {
            var others = await Orders.AsNoTracking()
                .Where(x => x.PartyUuid == o.PartyUuid && x.Uuid != o.Uuid && x.Status == RecordStatus.Active
                            && x.PostingStatus == PostingStatus.Final)
                .GroupBy(_ => 1)
                .Select(g => new { Total = g.Sum(x => x.TotalAmount), Paid = g.Sum(x => x.TotalPaidAmount) })
                .FirstOrDefaultAsync(ct);
            var otherTotal = others?.Total ?? 0;
            var otherPaid = others?.Paid ?? 0;
            previousDue = Money.Round(otherTotal - otherPaid);
            // All orders together, this one included: all ordered, all paid. Their difference is
            // exactly this order's due plus the previous due, i.e. the total due.
            accountTotal = Money.Round(otherTotal + o.TotalAmount);
            accountPaid = Money.Round(otherPaid + o.TotalPaidAmount);
        }

        return new OrderDetailDto(o.Uuid, o.TransactionType, o.OrderNumber!,
            new OrderCompanyDto(company.Uuid, company.CompanyName, company.CompanyCode),
            new OrderPartyDto(party.Uuid, party.Name, party.Code ?? "", BdMobile.ToDisplay(party.MobileNumber), party.Address, party.City),
            o.PaymentType, o.PostingStatus, o.OrderDate, o.Notes, o.TotalAmount, o.TotalPaidAmount, o.DueAmount,
            o.FinalizedDate, o.FinalizedByUserName, o.VoidedDate, o.VoidedByUserName, o.VoidReason,
            o.Revision, o.CreatedDate, o.UpdatedDate, o.CreatedByUserName, o.UpdatedByUserName, lines, payments,
            o.SendSms, smsBlocked, o.IsOpeningDue, previousDue, accountTotal, accountPaid);
    }

    /// <param name="Description">A one-line name for the document, used as an email subject.</param>
    public async Task<(byte[] Content, string FileName, string Description)> PdfAsync(Guid id, bool bangla, CancellationToken ct)
    {
        var detail = await GetAsync(id, ct);
        var company = await Db.Companies.AsNoTracking().FirstAsync(c => c.Uuid == detail.Company.Uuid, ct);
        var bytes = pdf.Render(detail, CompanyService.ToDto(company), bangla);
        var sales = Type == TransactionType.Sales;
        var prefix = sales ? "sales-invoice" : "purchase-order";
        return (bytes, $"{prefix}-{detail.OrderNumber}.pdf",
            $"{(sales ? "Sales invoice" : "Purchase order")} {detail.OrderNumber}");
    }

    /// <summary>
    /// The order with its company's address and phone, for a POS receipt that the browser prints
    /// on a thermal printer. Same access as the order itself.
    /// </summary>
    public async Task<OrderReceiptDto> ReceiptAsync(Guid id, CancellationToken ct)
    {
        var detail = await GetAsync(id, ct);
        var c = await Db.Companies.AsNoTracking().FirstAsync(x => x.Uuid == detail.Company.Uuid, ct);
        var address = string.Join(", ", new[] { c.AddressLine, c.City, c.State, c.PostalCode }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new OrderReceiptDto(detail, new ReceiptBusinessDto(
            c.CompanyName, address.Length > 0 ? address : null, c.PhoneNumber, c.Email, c.LicenseNumber));
    }

    // ================================================================== draft editing

    public async Task<OrderDetailDto> CreateAsync(OrderSaveRequest r, CancellationToken ct)
    {
        var order = new TOrder { Uuid = Guid.NewGuid(), PostingStatus = PostingStatus.Draft };
        await ApplyHeaderAsync(order, r, ct);
        order.SendSms = r.SendSms ?? (await BusinessSettingsService.SmsAsync(Db, ct)).SmsOnNewOrders;
        var lines = await BuildLinesAsync(order, r.Lines ?? [], [], ct);
        await ValidateDraftLinesAsync(lines.Where(l => l.IsActive).ToList(), ct);

        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        Orders.Add(order);
        await Db.SaveChangesAsync(ct); // header first: generates order number
        foreach (var l in lines) Lines.Add(l);
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(order.Uuid, ct);
    }

    public async Task<OrderDetailDto> UpdateAsync(Guid id, OrderSaveRequest r, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var order = await LockAsync(id, ct);
        RevisionGuard.Check(Db, order, r.Revision ?? Guid.Empty);
        PostingRules.EnsureDraft(order);

        await ApplyHeaderAsync(order, r, ct);
        if (r.SendSms is { } sendSms) order.SendSms = sendSms;
        var existing = await Lines.Where(l => l.OrderUuid == id && l.Status == RecordStatus.Active).ToListAsync(ct);
        var lines = await BuildLinesAsync(order, r.Lines ?? [], existing, ct);
        await ValidateDraftLinesAsync(lines.Where(l => l.IsActive).ToList(), ct);

        foreach (var l in lines.Where(l => existing.All(e => e.Uuid != l.Uuid))) Lines.Add(l);
        Touch(order);
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    public async Task<OrderDetailDto> DeleteLineAsync(Guid id, Guid lineId, Guid revision, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var order = await LockAsync(id, ct);
        RevisionGuard.Check(Db, order, revision);
        PostingRules.EnsureDraft(order);

        var line = (await Lines.FirstOrDefaultAsync(l => l.Uuid == lineId && l.OrderUuid == id && l.Status == RecordStatus.Active, ct))
            .OrNotFound("Line item");
        line.Status = RecordStatus.Deleted;
        order.TotalAmount = Money.Round(await Lines.Where(l => l.OrderUuid == id && l.Status == RecordStatus.Active && l.Uuid != lineId)
            .SumAsync(l => l.TotalPrice, ct));
        Touch(order);
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    /// <summary>Soft-deletes a whole DRAFT order.</summary>
    public async Task DeleteAsync(Guid id, Guid revision, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var order = await LockAsync(id, ct);
        RevisionGuard.Check(Db, order, revision);
        if (order.PostingStatus != PostingStatus.Draft)
            throw DomainException.Conflict(ErrorCodes.InvalidStatusTransition, "Only DRAFT orders can be deleted. Use VOID for finalized orders.");
        order.Status = RecordStatus.Deleted;
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    // ================================================================== previous due

    /// <summary>Largest previous due accepted - far above any real amount, well inside numeric(18,2).</summary>
    private const decimal MaxOpeningDue = 1_000_000_000m;

    /// <summary>
    /// Records what a customer owed the business (or the business owed a supplier) before it
    /// started using the app, without the old orders: a FINAL order with no line items and
    /// IsOpeningDue set. It shows in the order list and the dues, is collected with Add payment,
    /// never moves stock and sends no SMS of its own.
    /// </summary>
    public async Task<OrderDetailDto> CreateOpeningDueAsync(OpeningDueRequest r, CancellationToken ct)
    {
        var v = new Validator()
            .Required("partyUuid", r.PartyUuid, PartyLabel)
            .MaxLength("notes", r.Notes, "Notes", 1000);
        v.When(r.Amount is not > 0, "amount", "Previous due must be greater than 0.");
        v.When(r.Amount is > MaxOpeningDue, "amount", "Previous due is too large.");
        v.ThrowIfInvalid();

        if (!await Parties.AnyAsync(p => p.Uuid == r.PartyUuid && p.Status == RecordStatus.Active, ct))
            throw DomainException.Validation("partyUuid", $"Selected {PartyLabel.ToLower()} is not available.");

        var companies = Db.Companies.AsNoTracking().Where(c => c.Status == RecordStatus.Active);
        var companyUuid = r.CompanyUuid is { } cid
            ? (await companies.AnyAsync(c => c.Uuid == cid, ct) ? cid
                : throw DomainException.Validation("companyUuid", "Selected company is not available."))
            : await companies.OrderBy(c => c.CreatedDate).ThenBy(c => c.CompanyCode).Select(c => (Guid?)c.Uuid).FirstOrDefaultAsync(ct)
              ?? throw DomainException.Rule(ErrorCodes.BusinessRule, "Add a company before recording a previous due.");

        var now = clock.GetUtcNow();
        var order = new TOrder
        {
            Uuid = Guid.NewGuid(),
            IsOpeningDue = true,
            CompanyUuid = companyUuid,
            PartyUuid = r.PartyUuid!.Value,
            PaymentType = PaymentType.Due,
            PostingStatus = PostingStatus.Final,
            OrderDate = r.DueDate ?? Today,
            Notes = Validator.Clean(r.Notes),
            TotalAmount = Money.Round(r.Amount!.Value),
            FinalizedDate = now,
            FinalizedByUserUuid = User.UserUuid,
            FinalizedByUserName = User.UserName,
            // Payments made against it later send their SMS as usual (when the business wants them).
            SendSms = (await BusinessSettingsService.SmsAsync(Db, ct)).SmsOnNewOrders,
        };

        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        Orders.Add(order);
        await Db.SaveChangesAsync(ct); // generates the number
        await tx.CommitAsync(ct);
        return await GetAsync(order.Uuid, ct);
    }

    /// <summary>
    /// Corrects a previous due. The amount cannot drop below what has already been paid against
    /// it, and the date cannot move after its first payment.
    /// </summary>
    public async Task<OrderDetailDto> UpdateOpeningDueAsync(Guid id, OpeningDueUpdateRequest r, CancellationToken ct)
    {
        var v = new Validator().MaxLength("notes", r.Notes, "Notes", 1000);
        v.When(r.Amount is not > 0, "amount", "Previous due must be greater than 0.");
        v.When(r.Amount is > MaxOpeningDue, "amount", "Previous due is too large.");
        v.ThrowIfInvalid();

        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var order = await LockAsync(id, ct);
        RevisionGuard.Check(Db, order, r.Revision);
        if (!order.IsOpeningDue)
            throw DomainException.Rule(ErrorCodes.BusinessRule, "This is not a previous due.");
        if (order.PostingStatus != PostingStatus.Final)
            throw DomainException.Rule(ErrorCodes.BusinessRule, "This previous due is void.");

        var amount = Money.Round(r.Amount!.Value);
        if (amount < order.TotalPaidAmount)
            throw DomainException.Validation("amount",
                $"Previous due cannot be less than what is already paid ({Money.Format(order.TotalPaidAmount)}).");

        var date = r.DueDate ?? order.OrderDate;
        var firstPayment = await Payments.Where(p => p.OrderUuid == id && p.Status == RecordStatus.Active)
            .OrderBy(p => p.PaymentDate).Select(p => (DateOnly?)p.PaymentDate).FirstOrDefaultAsync(ct);
        if (firstPayment is { } first && date > first)
            throw DomainException.Validation("dueDate", "Date cannot be after the first payment.");

        order.TotalAmount = amount;
        order.OrderDate = date;
        order.Notes = Validator.Clean(r.Notes);
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    private async Task ApplyHeaderAsync(TOrder order, OrderSaveRequest r, CancellationToken ct)
    {
        var v = new Validator()
            .Required("companyUuid", r.CompanyUuid, "Company")
            .Required("partyUuid", r.PartyUuid, PartyLabel)
            .MaxLength("notes", r.Notes, "Notes", 1000);
        v.When(r.PaymentType is null, "paymentType", "Payment type is required.");
        v.ThrowIfInvalid();

        if (!await Db.Companies.AnyAsync(c => c.Uuid == r.CompanyUuid && c.Status == RecordStatus.Active, ct))
            throw DomainException.Validation("companyUuid", "Selected company is not available.");
        if (!await Parties.AnyAsync(p => p.Uuid == r.PartyUuid && p.Status == RecordStatus.Active, ct))
            throw DomainException.Validation("partyUuid", $"Selected {PartyLabel.ToLower()} is not available.");

        order.CompanyUuid = r.CompanyUuid!.Value;
        order.PartyUuid = r.PartyUuid!.Value;
        order.PaymentType = r.PaymentType!.Value;
        order.OrderDate = r.OrderDate ?? Today;
        order.Notes = Validator.Clean(r.Notes);
    }

    /// <summary>
    /// Builds the new set of lines. Existing lines found in the request are updated, new ones are created,
    /// and existing lines missing from the request are soft-deleted. Also recalculates the header total.
    /// Returns all touched lines (including deleted ones).
    /// </summary>
    private async Task<List<TLine>> BuildLinesAsync(TOrder order, IReadOnlyList<OrderLineRequest> requests, List<TLine> existing, CancellationToken ct)
    {
        var v = new Validator();
        var productIds = requests.Where(x => x.ProductUuid is not null).Select(x => x.ProductUuid!.Value).Distinct().ToList();
        var products = await Db.Products.AsNoTracking()
            .Where(p => productIds.Contains(p.Uuid) && p.Status == RecordStatus.Active)
            .ToDictionaryAsync(p => p.Uuid, ct);

        var result = new List<TLine>();
        var lineNo = 0;
        for (var i = 0; i < requests.Count; i++)
        {
            var req = requests[i];
            var field = $"lines[{i}]";
            if (req.ProductUuid is null) { v.Add($"{field}.productUuid", "Product is required."); continue; }
            if (req.QuantityType is null) { v.Add($"{field}.quantityType", "Quantity type is required."); continue; }
            if (!products.TryGetValue(req.ProductUuid.Value, out var product))
            {
                v.Add($"{field}.productUuid", "Selected product is not available.");
                continue;
            }

            var values = LineCalculator.Normalize(
                new LineInput(req.Uuid, req.ProductUuid.Value, req.QuantityType.Value, req.BoxQuantity, req.UnitQuantity,
                    req.TotalQuantity, req.PerUnitPrice, req.PerBoxPrice, req.TotalPrice),
                product, DefaultPrice(product), field, v);

            TLine line;
            if (req.Uuid is { } lineId && existing.FirstOrDefault(e => e.Uuid == lineId) is { } found)
            {
                line = found;
            }
            else
            {
                line = new TLine { Uuid = Guid.NewGuid(), OrderUuid = order.Uuid };
            }

            line.ProductUuid = product.Uuid;
            line.LineNumber = ++lineNo;
            LineCalculator.Apply(line, values);
            result.Add(line);
        }
        v.ThrowIfInvalid();

        foreach (var removed in existing.Where(e => result.All(r => r.Uuid != e.Uuid)))
        {
            removed.Status = RecordStatus.Deleted;
            result.Add(removed);
        }

        order.TotalAmount = Money.Round(result.Where(l => l.IsActive).Sum(l => l.TotalPrice));
        return result;
    }

    // ================================================================== posting

    public async Task<OrderDetailDto> FinalizeAsync(Guid id, Guid revision, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var order = await LockAsync(id, ct);
        RevisionGuard.Check(Db, order, revision);
        PostingRules.EnsureTransition(order.PostingStatus, PostingStatus.Final);

        var lines = await Lines.Where(l => l.OrderUuid == id && l.Status == RecordStatus.Active).ToListAsync(ct);
        if (lines.Count == 0)
            throw DomainException.Rule(ErrorCodes.BusinessRule, "Add at least one line item before finalizing.");

        var productIds = lines.Select(l => l.ProductUuid).Distinct().ToList();
        var inactive = await Db.Products.AsNoTracking()
            .Where(p => productIds.Contains(p.Uuid) && p.Status != RecordStatus.Active)
            .Select(p => p.ProductCode).ToListAsync(ct);
        if (inactive.Count > 0)
            throw DomainException.Rule(ErrorCodes.BusinessRule, $"These products are deleted: {string.Join(", ", inactive)}. Remove them from the order.");

        var sign = PostingRules.FinalizeSign(Type);
        var changes = LineCalculator.QuantityByProduct(lines).ToDictionary(kv => kv.Key, kv => kv.Value * sign);
        // A purchase brings stock in at what was paid for it, which moves the average cost;
        // a sale takes stock out at the average cost, which each line keeps as its cost of goods.
        var averages = await stock.ApplyMovementsAsync(changes, PostingRules.FinalizeMovement(Type),
            Type == TransactionType.Sales ? ReferenceType.SalesOrder : ReferenceType.PurchaseOrder,
            order.Uuid, order.OrderNumber!, ErrorCodes.InsufficientStock, "Not enough stock to finalize.", ct,
            Type == TransactionType.Purchase ? CostOf(Costing.UnitCostByProduct(lines)) : null);
        foreach (var line in lines.OfType<SalesOrderLineItem>())
            line.UnitCost = averages.GetValueOrDefault(line.ProductUuid);

        order.TotalAmount = Money.Round(lines.Sum(l => l.TotalPrice));
        order.PostingStatus = PostingStatus.Final;
        order.FinalizedDate = clock.GetUtcNow();
        order.FinalizedByUserUuid = User.UserUuid;
        order.FinalizedByUserName = User.UserName;
        await Db.SaveChangesAsync(ct);

        // SMS 1 of 2: the order is confirmed - its total, paid and due, and the party's total due.
        await QueueSmsAsync(order,
            Type == TransactionType.Sales ? "SALES_ORDER" : "PURCHASE_ORDER", order.Uuid,
            (company, account, language) => SmsTemplates.Order(Type, company, order.OrderNumber!, order.TotalAmount, order.TotalPaidAmount, account, order.IsOpeningDue, language), ct);

        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    public async Task<OrderDetailDto> VoidAsync(Guid id, VoidOrderRequest r, CancellationToken ct)
    {
        new Validator().Required("voidReason", r.VoidReason, "Void reason", 500).ThrowIfInvalid();

        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var order = await LockAsync(id, ct);
        RevisionGuard.Check(Db, order, r.Revision);
        PostingRules.EnsureTransition(order.PostingStatus, PostingStatus.Void);

        if (order.PostingStatus == PostingStatus.Final)
        {
            var hasPayments = await Payments.AnyAsync(p => p.OrderUuid == id && p.Status == RecordStatus.Active, ct);
            if (hasPayments)
                throw DomainException.Rule(ErrorCodes.OrderHasPayments, "Remove all payments from this order before voiding it.");

            var lines = await Lines.AsNoTracking().Where(l => l.OrderUuid == id && l.Status == RecordStatus.Active).ToListAsync(ct);
            var reverseSign = -PostingRules.FinalizeSign(Type);
            var changes = LineCalculator.QuantityByProduct(lines).ToDictionary(kv => kv.Key, kv => kv.Value * reverseSign);
            // The stock goes back at the cost it moved at: a voided purchase leaves the average cost
            // as if it had never arrived, and a voided sale returns its units at their recorded cost.
            var costs = Type == TransactionType.Purchase ? Costing.UnitCostByProduct(lines) : SoldCostByProduct(lines);
            await stock.ApplyMovementsAsync(changes, PostingRules.VoidMovement(Type),
                Type == TransactionType.Sales ? ReferenceType.SalesOrder : ReferenceType.PurchaseOrder,
                order.Uuid, order.OrderNumber!, ErrorCodes.NegativeStockOnVoid,
                "Cannot void: the purchased stock has already been used.", ct, CostOf(costs));
        }

        order.PostingStatus = PostingStatus.Void;
        order.VoidedDate = clock.GetUtcNow();
        order.VoidedByUserUuid = User.UserUuid;
        order.VoidedByUserName = User.UserName;
        order.VoidReason = r.VoidReason!.Trim();

        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    /// <summary>
    /// Switches SMS for this order on or off - also after it is finalized, so the next payment's
    /// SMS can still be turned on or off. Changes nothing already sent.
    /// </summary>
    public async Task<OrderDetailDto> SetSmsAsync(Guid id, OrderSmsRequest r, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var order = await LockAsync(id, ct);
        RevisionGuard.Check(Db, order, r.Revision);
        if (order.PostingStatus == PostingStatus.Void)
            throw DomainException.Rule(ErrorCodes.BusinessRule, "This order is void.");
        order.SendSms = r.SendSms;
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    // ================================================================== payments

    public async Task<OrderDetailDto> AddPaymentAsync(Guid id, AddPaymentRequest r, CancellationToken ct)
    {
        // Order and payment dates may be in the future: "today" in Bangladesh is still yesterday for
        // someone east of it (Malaysia, say) after midnight, and a date set ahead is the user's choice.
        var today = Today;
        var v = new Validator().MaxLength("paymentNote", r.PaymentNote, "Payment note", 500);
        v.When(r.PaymentAmount is not > 0, "paymentAmount", "Payment amount must be greater than 0.");
        v.ThrowIfInvalid();

        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var order = await LockAsync(id, ct);
        RevisionGuard.Check(Db, order, r.Revision);
        if (order.PostingStatus != PostingStatus.Final)
            throw DomainException.Rule(ErrorCodes.BusinessRule, "Payments can be added only to FINAL orders.");

        var date = r.PaymentDate ?? today;
        if (date < order.OrderDate)
            throw DomainException.Validation("paymentDate", "Payment date cannot be before the order date.");

        var amount = Money.Round(r.PaymentAmount!.Value);
        if (order.TotalPaidAmount + amount > order.TotalAmount)
            throw DomainException.Rule(ErrorCodes.Overpayment,
                $"Payment exceeds the due amount. Due is {Money.Format(order.DueAmount)}.");

        var payment = new TPayment
        {
            Uuid = Guid.NewGuid(),
            OrderUuid = id,
            PaymentDate = date,
            PaymentAmount = amount,
            PaymentMethod = r.PaymentMethod ?? PaymentMethod.Cash,
            PaymentNote = Validator.Clean(r.PaymentNote),
        };
        Payments.Add(payment);
        order.TotalPaidAmount = Money.Round(order.TotalPaidAmount + amount);
        await Db.SaveChangesAsync(ct);

        // SMS 2 of 2: after the payment - this order paid and due so far, and the party's total due.
        await QueueSmsAsync(order,
            Type == TransactionType.Sales ? "SALES_ORDER_PAYMENT" : "PURCHASE_ORDER_PAYMENT", payment.Uuid,
            (company, account, language) => SmsTemplates.Order(Type, company, order.OrderNumber!, order.TotalAmount, order.TotalPaidAmount, account, order.IsOpeningDue, language), ct);

        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    /// <summary>
    /// Outbox pattern (SRS 11.3): the SMS row is committed in the same transaction as the change it
    /// reports and sent later by the worker. Call after the change is saved, so the running account
    /// - every FINAL order of this kind for the same customer or supplier - already includes it.
    /// </summary>
    private async Task QueueSmsAsync(TOrder order, string referenceType, Guid referenceUuid,
        Func<string, AccountTotals, SmsLanguage, string> message, CancellationToken ct)
    {
        // Three switches, all needed: the order, the customer or supplier, and the business.
        if (!order.SendSms) return;
        var party = await Parties.AsNoTracking().FirstAsync(p => p.Uuid == order.PartyUuid, ct);
        var business = await BusinessSettingsService.SmsAsync(Db, ct);
        if (!SmsRules.ShouldSend(order.SendSms, party.SmsEnabled, business.SmsEnabled)) return;

        var company = await Db.Companies.AsNoTracking().FirstAsync(c => c.Uuid == order.CompanyUuid, ct);
        var finals = Orders.AsNoTracking().Where(o =>
            o.PartyUuid == order.PartyUuid && o.Status == RecordStatus.Active && o.PostingStatus == PostingStatus.Final);
        var account = new AccountTotals(
            Money.Round(await finals.SumAsync(o => o.TotalAmount, ct)),
            Money.Round(await finals.SumAsync(o => o.TotalPaidAmount, ct)));

        var now = clock.GetUtcNow();
        var text = message(company.CompanyName, account, business.SmsLanguage);
        var parts = SmsParts.Count(text);

        // Prepaid SMS: the message takes its parts from the balance in this same transaction. With
        // too few left it is kept as SKIPPED with the reason, and can be sent later with Retry.
        var status = sms.Enabled ? SmsStatus.Pending : SmsStatus.Skipped;
        string? reason = null;
        short charged = 0;
        if (sms.Enabled && await credits.ChargesAsync(order.TenantUuid, ct))
        {
            if (await SmsCreditService.TryChargeAsync(Db, order.TenantUuid, parts, now, ct)) charged = (short)parts;
            else (status, reason) = (SmsStatus.Skipped, SmsCreditService.NoBalanceMessage);
        }

        Db.SmsOutbox.Add(new SmsOutbox
        {
            Uuid = Guid.NewGuid(),
            RecipientNumber = party.MobileNumber,
            Message = text,
            SmsParts = (short)parts,
            ChargedParts = charged,
            ReferenceType = referenceType,
            ReferenceUuid = referenceUuid,
            Status = status,
            NextAttemptDate = status == SmsStatus.Pending ? now : null,
            LastError = reason,
            CreatedDate = now,
        });
    }

    public async Task<OrderDetailDto> DeletePaymentAsync(Guid id, Guid paymentId, Guid revision, CancellationToken ct)
    {
        await using var tx = await Db.Database.BeginTransactionAsync(ct);
        var order = await LockAsync(id, ct);
        RevisionGuard.Check(Db, order, revision);
        if (order.PostingStatus != PostingStatus.Final)
            throw DomainException.Rule(ErrorCodes.BusinessRule, "Payments can be removed only from FINAL orders.");

        var payment = (await Payments.FirstOrDefaultAsync(p => p.Uuid == paymentId && p.OrderUuid == id && p.Status == RecordStatus.Active, ct))
            .OrNotFound("Payment");
        payment.Status = RecordStatus.Deleted;
        order.TotalPaidAmount = Money.Round(Math.Max(0, order.TotalPaidAmount - payment.PaymentAmount));
        await Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return await GetAsync(id, ct);
    }

    // ================================================================== helpers

    /// <summary>Loads the order header with a row lock (SELECT ... FOR UPDATE). Must be called inside a transaction.</summary>
    private async Task<TOrder> LockAsync(Guid id, CancellationToken ct)
    {
        // Not composed further, so the SQL runs exactly as written: the business condition is in
        // the statement itself instead of coming from the query filter. The id comes from the URL,
        // so without it another business's order could be locked; row-level security also applies.
        var rows = await Orders
            .FromSqlRaw("SELECT * FROM " + OrderTable + " WHERE uuid = {0} AND tenant_uuid = {1} FOR UPDATE", id, User.RequireTenant())
            .IgnoreQueryFilters()
            .ToListAsync(ct);
        var order = rows.FirstOrDefault();
        if (order is null || order.Status != RecordStatus.Active) throw DomainException.NotFound(Label);
        return order;
    }

    /// <summary>A product's cost from the given list; the current average cost for any product not in it.</summary>
    private static Func<Guid, decimal, decimal> CostOf(IReadOnlyDictionary<Guid, decimal> costs) =>
        (productUuid, average) => costs.TryGetValue(productUuid, out var cost) ? cost : average;

    /// <summary>
    /// The recorded cost per product of a sale's lines (quantity-weighted). A product with a line
    /// that has no recorded cost is left out, so it returns at the current average cost.
    /// </summary>
    private static Dictionary<Guid, decimal> SoldCostByProduct(IEnumerable<TLine> lines) =>
        lines.OfType<SalesOrderLineItem>()
            .Where(l => l.IsActive && l.TotalQuantity > 0)
            .GroupBy(l => l.ProductUuid)
            .Where(g => g.All(l => l.UnitCost is not null))
            .ToDictionary(g => g.Key, g => Costing.Round(g.Sum(l => l.TotalQuantity * l.UnitCost!.Value) / g.Sum(l => l.TotalQuantity)));

    /// <summary>Forces a new revision on the header when only child rows changed.</summary>
    private static void Touch(TOrder order) => order.Revision = Guid.NewGuid();
}

public sealed class PurchaseOrderService(IAppDbContext db, ICurrentUser user, StockService stock, ISmsSender sms, IOrderPdfRenderer pdf,
    SmsCreditService credits, TimeProvider clock)
    : OrderService<PurchaseOrder, PurchaseOrderLineItem, PurchaseOrderPayment, Supplier>(db, user, stock, sms, pdf, credits, clock)
{
    protected override TransactionType Type => TransactionType.Purchase;
    protected override string OrderTable => "purchase_order";
    protected override string Label => "Purchase order";
    protected override string PartyLabel => "Supplier";
    protected override Guid? LinkedPartyUuid => User.SupplierUuid;
    protected override decimal DefaultPrice(Product product) => product.ProductPurchasePrice;
}

public sealed class SalesOrderService(IAppDbContext db, ICurrentUser user, StockService stock, ISmsSender sms, IOrderPdfRenderer pdf,
    SmsCreditService credits, TimeProvider clock)
    : OrderService<SalesOrder, SalesOrderLineItem, SalesOrderPayment, Customer>(db, user, stock, sms, pdf, credits, clock)
{
    private readonly StockService _stock = stock;

    protected override TransactionType Type => TransactionType.Sales;
    protected override string OrderTable => "sales_order";
    protected override string Label => "Sales order";
    protected override string PartyLabel => "Customer";
    protected override Guid? LinkedPartyUuid => User.CustomerUuid;
    protected override decimal DefaultPrice(Product product) => product.ProductSalesPrice;

    /// <summary>SRS 8.2: total quantity per product on this order must not exceed current stock (warning check; finalize re-checks with locks).</summary>
    protected override async Task ValidateDraftLinesAsync(IReadOnlyList<SalesOrderLineItem> lines, CancellationToken ct)
    {
        var needed = LineCalculator.QuantityByProduct(lines);
        if (needed.Count == 0) return;
        var balances = await _stock.CurrentBalancesAsync(needed.Keys, ct);
        var shortIds = needed.Where(n => n.Value > balances.GetValueOrDefault(n.Key)).Select(n => n.Key).ToList();
        if (shortIds.Count == 0) return;

        var products = await Db.Products.AsNoTracking().Where(p => shortIds.Contains(p.Uuid)).ToDictionaryAsync(p => p.Uuid, ct);
        var details = shortIds.Select(id => new StockShortage(id, products[id].ProductCode, products[id].ProductName,
            balances.GetValueOrDefault(id), needed[id])).ToList();
        var text = string.Join("; ", details.Select(d => $"{d.ProductName} ({d.ProductCode}): available {d.Available}, requested {d.Required}"));
        throw DomainException.Rule(ErrorCodes.InsufficientStock, $"Not enough stock. {text}", details);
    }
}
