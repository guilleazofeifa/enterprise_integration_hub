using System.Net;
using System.Net.Mail;
using Hub.Common.Security;
using Hub.Common;
using Hub.Messaging;
using Hub.Messaging.Outbox;
using Hub.Messaging.Contracts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Cosmos;

namespace CustomerService.Customers;

public static class CustomerEndpoints
{
    public static IEndpointRouteBuilder MapCustomerEndpoints(this IEndpointRouteBuilder app)
    {
        var customers = app.MapGroup("/customers");

        customers.MapPost("/", CreateAsync).RequireAuthorization(Scopes.CustomersWrite);
        customers.MapGet("/", ListAsync).RequireAuthorization(Scopes.CustomersRead);
        customers.MapGet("/{id}", GetAsync).RequireAuthorization(Scopes.CustomersRead);
        customers.MapPut("/{id}", UpdateAsync).RequireAuthorization(Scopes.CustomersWrite);

        return app;
    }

    private static async Task<IResult> CreateAsync(
        CreateCustomerRequest request, ICustomerRepository repository, ICorrelationAccessor correlation, CancellationToken ct)
    {
        var errors = Validate(request.Name, request.Email, required: true);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var now = DateTimeOffset.UtcNow;
        var customer = new Customer(
            $"CUS-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            request.Name!.Trim(),
            request.Email!.Trim(),
            now,
            now);

        Customer created;
        try
        {
            // The event is stored in the same document write as the customer: both commit or neither does.
            created = await repository.CreateAsync(customer, [OutboxEvent.Create(Topics.Customers, EventTypes.CustomerCreated, correlation.Current, ToEvent(customer), now)], ct);
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            return Results.Conflict(new { error = "A customer with this id already exists; retry." });
        }

        return Results.Created($"/customers/{created.Id}", created);
    }

    private static async Task<IResult> GetAsync(string id, ICustomerRepository repository, CancellationToken ct)
    {
        var customer = await repository.GetAsync(id, ct);
        return customer is null ? Results.NotFound() : Results.Ok(customer);
    }

    private static async Task<IResult> ListAsync(ICustomerRepository repository, CancellationToken ct) =>
        Results.Ok(await repository.ListAsync(ct));

    private static async Task<IResult> UpdateAsync(
        string id, UpdateCustomerRequest request, [FromHeader(Name = "If-Match")] string? ifMatch,
        ICustomerRepository repository, ICorrelationAccessor correlation, CancellationToken ct)
    {
        var errors = Validate(request.Name, request.Email, required: false);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var existing = await repository.GetAsync(id, ct);
        if (existing is null)
        {
            return Results.NotFound();
        }

        var updated = existing with
        {
            Name = request.Name?.Trim() ?? existing.Name,
            Email = request.Email?.Trim() ?? existing.Email,
            UpdatedAt = DateTimeOffset.UtcNow,
            // Honour the caller's If-Match; otherwise still guard the read-modify-write window.
            ETag = string.IsNullOrWhiteSpace(ifMatch) ? existing.ETag : ifMatch.Trim(),
        };

        Customer? stored;
        try
        {
            stored = await repository.ReplaceAsync(
                updated,
                [OutboxEvent.Create(Topics.Customers, EventTypes.CustomerUpdated, correlation.Current, ToEvent(updated), updated.UpdatedAt)],
                ct);
        }
        catch (VersionConflictException)
        {
            return Results.StatusCode(StatusCodes.Status412PreconditionFailed);
        }

        if (stored is null)
        {
            return Results.NotFound();
        }

        return Results.Ok(stored);
    }

    private static CustomerEvent ToEvent(Customer customer) =>
        new(customer.Id, customer.Name, customer.Email, customer.UpdatedAt);

    /// <param name="required">True on create (both fields mandatory); on update only supplied fields are checked.</param>
    private static Dictionary<string, string[]> Validate(string? name, string? email, bool required)
    {
        var errors = new Dictionary<string, string[]>();

        if (required ? string.IsNullOrWhiteSpace(name) : name is not null && string.IsNullOrWhiteSpace(name))
        {
            errors["name"] = ["Name is required."];
        }

        if (required ? !IsValidEmail(email) : email is not null && !IsValidEmail(email))
        {
            errors["email"] = ["A valid email address is required."];
        }

        return errors;
    }

    private static bool IsValidEmail(string? email) =>
        !string.IsNullOrWhiteSpace(email)
        && MailAddress.TryCreate(email.Trim(), out var address)
        && address.Address == email.Trim();
}
