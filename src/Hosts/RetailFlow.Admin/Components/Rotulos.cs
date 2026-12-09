using System.Globalization;

namespace RetailFlow.Admin.Components;

/// <summary>A status as the operator reads it: the words and the tag's tone.</summary>
public readonly record struct Rotulo(string Texto, string Classe)
{
    public static Rotulo Ok(string texto) => new(texto, "ok");
    public static Rotulo Atencao(string texto) => new(texto, "atencao");
    public static Rotulo Urgente(string texto) => new(texto, "urgente");
    public static Rotulo Neutra(string texto) => new(texto, "neutra");
}

/// <summary>
/// The API speaks in enum names (Active, Fleet, BuyRenewal); the operator should not have
/// to. One place turns them into Portuguese and a tone, so every screen says the same thing.
/// </summary>
internal static class Rotulos
{
    public static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public static Rotulo Dispositivo(string status) => status switch
    {
        "Active" => Rotulo.Ok("Ativo"),
        "Revoked" => Rotulo.Neutra("Revogado"),
        _ => Rotulo.Neutra(status),
    };

    public static string Anel(string ring) => ring switch
    {
        "Internal" => "Interno",
        "Pilot" => "Piloto",
        "Early" => "Antecipado",
        "Fleet" => "Frota",
        _ => ring,
    };

    public static Rotulo Atualizacao(string status) => status switch
    {
        "Idle" => Rotulo.Ok("Em dia"),
        "Pending" => Rotulo.Neutra("Pendente"),
        "Downloading" => Rotulo.Neutra("Baixando"),
        "Staged" => Rotulo.Neutra("Pronta para ativar"),
        "Failed" => Rotulo.Urgente("Falhou"),
        "RolledBack" => Rotulo.Atencao("Revertida"),
        _ => Rotulo.Neutra(status),
    };

    public static Rotulo Certificado(string? stage) => stage switch
    {
        null => Rotulo.Neutra("Não informado"),
        "Valid" => Rotulo.Ok("Válido"),
        "BuyRenewal" => Rotulo.Atencao("Comprar renovação"),
        "Distribute" => Rotulo.Atencao("Instalar o novo"),
        "Escalate" => Rotulo.Urgente("Vence em breve"),
        "Expired" => Rotulo.Urgente("Vencido"),
        _ => Rotulo.Neutra(stage),
    };

    public static Rotulo NotaFiscal(string status) => status switch
    {
        "authorized" => Rotulo.Ok("Autorizada"),
        "cancelled" => Rotulo.Neutra("Cancelada"),
        "rejected" => Rotulo.Urgente("Rejeitada"),
        "indeterminate" => Rotulo.Urgente("Sem resposta da SEFAZ"),
        "contingency_pending" => Rotulo.Atencao("Em contingência"),
        "pending" => Rotulo.Atencao("Pendente"),
        _ => Rotulo.Neutra(status),
    };

    public static string Modelo(int model) => model switch
    {
        65 => "NFC-e",
        55 => "NF-e",
        _ => model.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>12.345.678/0001-95 or 123.456.789-09; anything else as it came.</summary>
    public static string Documento(string? digits) => digits switch
    {
        { Length: 14 } d => $"{d[..2]}.{d[2..5]}.{d[5..8]}/{d[8..12]}-{d[12..]}",
        { Length: 11 } d => $"{d[..3]}.{d[3..6]}.{d[6..9]}-{d[9..]}",
        _ => digits ?? string.Empty,
    };

    public static string Dinheiro(decimal value) => value.ToString("C", PtBr);

    public static string Divergencia(string kind) => kind switch
    {
        "RejectedByErp" => "Recusada pelo ERP",
        "MissingInErp" => "Falta no ERP",
        "UnknownToPdv" => "Desconhecida pela loja",
        _ => kind,
    };

    /// <summary>"há 3 min", "há 2 h", "ontem às 14:05", "12/11 às 09:30".</summary>
    public static string Desde(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } a) return "nunca";
        var passed = now - a;
        if (passed < TimeSpan.FromMinutes(1)) return "agora há pouco";
        if (passed < TimeSpan.FromHours(1)) return $"há {(int)passed.TotalMinutes} min";
        if (passed < TimeSpan.FromHours(24)) return $"há {(int)passed.TotalHours} h";
        var local = a.ToLocalTime();
        return local.Date == now.ToLocalTime().Date.AddDays(-1)
            ? $"ontem às {local:HH:mm}"
            : local.ToString("dd/MM 'às' HH:mm", PtBr);
    }

    public static string Curto(Guid id) => id.ToString()[..8];

    public static string Plural(int n, string um, string varios) => n == 1 ? $"1 {um}" : $"{n.ToString(PtBr)} {varios}";
}
