using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Plaza.Contracts;
using Plaza.Messaging;
using Plaza.Orders.Data;
using Plaza.Orders.Domain;
using Plaza.ServiceDefaults;

namespace Plaza.Orders;

public sealed record PlaceOrderLine(Guid ProductId, int Quantity);

public sealed record PlaceOrderRequest(Guid CustomerId, string? PaymentToken, IReadOnlyList<PlaceOrderLine>? Lines);

public sealed record OrderItemResponse(Guid ProductId, string ProductName, long UnitPriceCents, int Quantity);

public sealed record OrderResponse(
    Guid Id,
    Guid CustomerId,
    string Status,
    long TotalCents,
    string Currency,
    string? FailureReason,
    IReadOnlyList<OrderItemResponse> Items,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset ExpiresAt);

public static partial class OrderEndpoints
{
    public const int MaxLines = 50;
    public const int MaxQuantityPerProduct = 100;
    public const int MaxListed = 50;

    /// <summary>The request header that carries the client's key for an order.</summary>
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>Set on the response when the order was placed by an earlier request with the same key.</summary>
    public const string ReplayedHeader = "Idempotent-Replayed";

    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var orders = app.MapGroup("/orders");
        orders.MapPost("/", PlaceAsync);
        orders.MapGet("/{id:guid}", GetAsync).WithName("GetOrder");
        orders.MapGet("/", ListByCustomerAsync);
        return app;
    }

    /// <summary>
    /// Accepts an order and starts the checkout. The response is 202: the order is durable,
    /// but stock and payment are decided asynchronously; poll <c>GET /orders/{id}</c>.
    /// <para>
    /// The request carries an <c>Idempotency-Key</c>. The same customer sending the same key
    /// again gets the order it placed the first time, never a second one (ADR 0026).
    /// </para>
    /// </summary>
    private static async Task<Results<AcceptedAtRoute<OrderResponse>, ValidationProblem, ProblemHttpResult>> PlaceAsync(
        PlaceOrderRequest request,
        [FromHeader(Name = IdempotencyKeyHeader)] string? idempotencyKey,
        HttpResponse response,
        OrdersDbContext db,
        CatalogClient catalog,
        IOptions<CheckoutOptions> checkout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var errors = Validate(request, idempotencyKey);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Repeated products are merged, so one product is always one line downstream.
        var quantities = request.Lines!
            .GroupBy(l => l.ProductId)
            .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        if (quantities.Values.Any(q => q > MaxQuantityPerProduct))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["lines"] = [$"At most {MaxQuantityPerProduct} units per product."],
            });
        }

        var requestHash = RequestHash(request.PaymentToken!, quantities);

        // A key seen before is answered with its order, before Catalog is asked anything: a
        // retry after a lost response must work even while Catalog does not.
        if (await FindByKeyAsync(db, request.CustomerId, idempotencyKey!, cancellationToken) is { } placed)
        {
            return Replay(placed, requestHash, response);
        }

        IReadOnlyDictionary<Guid, CatalogProduct> products;
        try
        {
            products = await catalog.GetProductsAsync(quantities.Keys, cancellationToken);
        }
        catch (Exception ex) when (HttpResilience.IsUnavailable(ex, cancellationToken))
        {
            return TypedResults.Problem(
                title: "Catalog is unavailable", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var unknown = quantities.Keys.Where(id => !products.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["lines"] = [$"Unknown products: {string.Join(", ", unknown)}"],
            });
        }

        var currencies = products.Values.Select(p => p.Currency).Distinct().ToList();
        if (currencies.Count != 1)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["lines"] = ["All products in an order must be priced in the same currency."],
            });
        }

        var items = quantities
            .Select(q => new OrderItem
            {
                ProductId = q.Key,
                ProductName = products[q.Key].Name,
                UnitPriceCents = products[q.Key].PriceCents,
                Quantity = q.Value,
            })
            .ToList();

        var order = Order.Place(
            request.CustomerId,
            idempotencyKey!,
            requestHash,
            request.PaymentToken!,
            currencies[0],
            items,
            timeProvider.GetUtcNow(),
            checkout.Value.ReservationTtl);

        // The order and the event that starts the checkout commit together (ADR 0004).
        db.Orders.Add(order);
        db.EnqueueMessage(
            Topics.Orders,
            order.Id.ToString(),
            new OrderPlaced(order.Id, [.. items.Select(i => new OrderLine(i.ProductId, i.Quantity))]));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsSameKeyAgain(ex))
        {
            // The same key arrived twice at once and the other request placed the order first.
            // Nothing of this one was stored, its OrderPlaced message included.
            db.ChangeTracker.Clear();
            var winner = await FindByKeyAsync(db, request.CustomerId, idempotencyKey!, cancellationToken);
            return Replay(winner!, requestHash, response);
        }

        return TypedResults.AcceptedAtRoute(ToResponse(order), "GetOrder", new { id = order.Id });
    }

    private static Task<Order?> FindByKeyAsync(OrdersDbContext db, Guid customerId, string idempotencyKey, CancellationToken cancellationToken) =>
        db.Orders.AsNoTracking()
            .FirstOrDefaultAsync(o => o.CustomerId == customerId && o.IdempotencyKey == idempotencyKey, cancellationToken);

    /// <summary>The order a key already placed, or a refusal when the key now comes with a different order.</summary>
    private static Results<AcceptedAtRoute<OrderResponse>, ValidationProblem, ProblemHttpResult> Replay(
        Order order, string requestHash, HttpResponse response)
    {
        if (order.RequestHash != requestHash)
        {
            // Answering with the first order would hide a client bug; placing a second one
            // would make the key mean nothing.
            return TypedResults.Problem(
                title: "Idempotency key already used",
                detail: "This idempotency key was already used for a different order. Use a new key for a new order.",
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        response.Headers[ReplayedHeader] = "true";
        return TypedResults.AcceptedAtRoute(ToResponse(order), "GetOrder", new { id = order.Id });
    }

    private static bool IsSameKeyAgain(DbUpdateException exception) =>
        exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: OrdersDbContext.IdempotencyIndex,
        };

    /// <summary>
    /// What a request asks for, however it is written: the payment token and the merged lines in
    /// product order, hashed with SHA-256. Two requests with the same key and the same hash are
    /// the same order.
    /// </summary>
    internal static string RequestHash(string paymentToken, IReadOnlyDictionary<Guid, int> quantities)
    {
        var canonical = new StringBuilder(paymentToken);
        foreach (var (productId, quantity) in quantities.OrderBy(q => q.Key))
        {
            canonical.Append('\n').Append(productId.ToString("N")).Append(':').Append(quantity.ToString(CultureInfo.InvariantCulture));
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    private static async Task<Results<Ok<OrderResponse>, NotFound>> GetAsync(
        Guid id, OrdersDbContext db, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, cancellationToken);
        return order is null ? TypedResults.NotFound() : TypedResults.Ok(ToResponse(order));
    }

    /// <summary>A customer's most recent orders, newest first. Internal: the caller vouches for the customer id.</summary>
    private static async Task<Results<Ok<List<OrderResponse>>, ValidationProblem>> ListByCustomerAsync(
        Guid customerId, OrdersDbContext db, CancellationToken cancellationToken, int limit = 20)
    {
        if (customerId == Guid.Empty || limit is < 1 or > MaxListed)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["query"] = [$"customerId is required and limit must be between 1 and {MaxListed}."],
            });
        }

        // Order ids are UUIDv7, so ordering by id is ordering by creation time.
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.CustomerId == customerId)
            .OrderByDescending(o => o.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(orders.ConvertAll(ToResponse));
    }

    internal static Dictionary<string, string[]> Validate(PlaceOrderRequest request, string? idempotencyKey)
    {
        var errors = new Dictionary<string, string[]>();

        if (idempotencyKey is null || !IdempotencyKeyPattern().IsMatch(idempotencyKey))
        {
            errors["idempotencyKey"] =
            [
                $"An {IdempotencyKeyHeader} of 1 to {Order.MaxIdempotencyKeyLength} letters, digits, '-' or '_' is required. A new UUID per order is a good choice.",
            ];
        }

        if (request.CustomerId == Guid.Empty)
        {
            errors["customerId"] = ["customerId is required."];
        }

        if (request.PaymentToken is null || !PaymentTokenPattern().IsMatch(request.PaymentToken))
        {
            // Rejecting anything that is not token-shaped also keeps bare card numbers out.
            errors["paymentToken"] = ["paymentToken must be a payment provider token (tok_...)."];
        }
        else if (ContainsCardNumber(request.PaymentToken))
        {
            // Token-shaped, but with a card number inside ("tok_4111..."): a client that got this
            // wrong must not have the number stored, published or logged as a token.
            errors["paymentToken"] = ["paymentToken must not contain a card number."];
        }

        if (request.Lines is null || request.Lines.Count is 0 or > MaxLines)
        {
            errors["lines"] = [$"Between 1 and {MaxLines} lines are required."];
        }
        else if (request.Lines.Any(l => l.ProductId == Guid.Empty || l.Quantity is < 1 or > MaxQuantityPerProduct))
        {
            errors["lines"] = [$"Each line needs a productId and a quantity between 1 and {MaxQuantityPerProduct}."];
        }

        return errors;
    }

    private static OrderResponse ToResponse(Order order) => new(
        order.Id,
        order.CustomerId,
        order.Status.ToString(),
        order.TotalCents,
        order.Currency,
        order.FailureReason,
        [.. order.Items.Select(i => new OrderItemResponse(i.ProductId, i.ProductName, i.UnitPriceCents, i.Quantity))],
        order.CreatedAt,
        order.UpdatedAt,
        order.ExpiresAt);

    private const int MinCardDigits = 13;
    private const int MaxCardDigits = 19;

    /// <summary>
    /// True when the text holds 13 to 19 digits in a row, underscores allowed between them, that
    /// pass the Luhn check: what a payment card number looks like. Provider tokens are opaque
    /// and have no reason to carry one.
    /// </summary>
    internal static bool ContainsCardNumber(string text)
    {
        foreach (Match run in DigitRun().Matches(text))
        {
            var digits = run.Value.Replace("_", "", StringComparison.Ordinal);
            for (var length = MinCardDigits; length <= Math.Min(MaxCardDigits, digits.Length); length++)
            {
                for (var start = 0; start + length <= digits.Length; start++)
                {
                    if (PassesLuhn(digits.AsSpan(start, length)))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool PassesLuhn(ReadOnlySpan<char> digits)
    {
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = digits[digits.Length - 1 - i] - '0';
            if (i % 2 == 1)
            {
                digit *= 2;
                if (digit > 9)
                {
                    digit -= 9;
                }
            }

            sum += digit;
        }

        return sum % 10 == 0;
    }

    [GeneratedRegex(@"\Atok_[A-Za-z0-9_]{4,64}\z")] // \z, not $: $ would accept a trailing newline
    private static partial Regex PaymentTokenPattern();

    [GeneratedRegex(@"[0-9](?:_?[0-9]){12,}")]
    private static partial Regex DigitRun();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex IdempotencyKeyPattern();
}
