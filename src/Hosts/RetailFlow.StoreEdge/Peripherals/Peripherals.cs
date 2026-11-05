namespace RetailFlow.StoreEdge.Peripherals;

// C4 "Hardware": the layer that generates most field calls. Every peripheral sits
// behind one abstraction (OPOS / UnifiedPOS), so a new printer model is a driver
// change, not a POS change. Implementations land with the POS App (Fase 3).

/// <summary>ESC/POS printer, in its many dialects. Prints the DANFE NFC-e with QR Code.</summary>
public interface IReceiptPrinter
{
    Task PrintAsync(ReadOnlyMemory<byte> escPos, CancellationToken cancellationToken = default);
}

/// <summary>Opens on a command sent through the printer.</summary>
public interface ICashDrawer
{
    Task OpenAsync(CancellationToken cancellationToken = default);
}

/// <summary>Items sold by weight. In a supermarket, a subsystem of its own.</summary>
public interface IScale
{
    /// <summary>Weight in kilograms, up to the 4 decimals NF-e qCom allows.</summary>
    Task<decimal> ReadWeightAsync(CancellationToken cancellationToken = default);
}

/// <summary>Barcode and QR reader.</summary>
public interface IBarcodeScanner
{
    event EventHandler<string>? Scanned;
}

/// <summary>Required in part of the states.</summary>
public interface ICustomerDisplay
{
    Task ShowAsync(string line1, string line2, CancellationToken cancellationToken = default);
}
