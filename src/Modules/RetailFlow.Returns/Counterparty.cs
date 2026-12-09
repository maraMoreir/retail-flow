using RetailFlow.SharedKernel.Results;

namespace RetailFlow.Returns;

/// <summary>
/// The consumer as the return NF-e names them: model 55 has a counterparty, address
/// included. Typed at the counter and checked there - the Store Edge offline and the cloud
/// on sync apply the same check - because a return without it would only be discovered
/// later, by the Fiscal container, with the customer gone. Passed on to the fiscal document
/// and not kept in the returns tables; the CPF never goes into an error (ADR-0027).
/// </summary>
public sealed record Counterparty(
    string Cpf, string Name, string Street, string Number, string District, int CityCode, string City, string State, string ZipCode)
{
    public static Error? ProblemOf(Counterparty? consumer)
    {
        if (consumer is null) return CounterpartyErrors.Required;
        if (!SharedKernel.Identity.Cpf.IsValid(consumer.Cpf)) return CounterpartyErrors.InvalidCpf;

        string?[] required = [consumer.Name, consumer.Street, consumer.Number, consumer.District, consumer.City, consumer.State, consumer.ZipCode];
        return required.Any(string.IsNullOrWhiteSpace) || consumer.CityCode <= 0 || consumer.State.Length != 2 || consumer.ZipCode.Length != 8
            ? CounterpartyErrors.IncompleteAddress
            : null;
    }
}

public static class CounterpartyErrors
{
    public static readonly Error Required = Error.Validation(
        "returns.consumer_required", "The return NF-e names the consumer: CPF, name and address.");

    public static readonly Error InvalidCpf = Error.Validation("returns.invalid_cpf", "The CPF is not valid.");

    public static readonly Error IncompleteAddress = Error.Validation(
        "returns.incomplete_address", "Name, street, number, district, city (IBGE code), state and ZIP are required.");
}
