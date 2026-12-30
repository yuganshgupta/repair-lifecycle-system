namespace RepairSystem.Api.Validation;

public interface IPurchaseInvoicePdfValidator
{
    bool IsValidPdf(byte[] fileData);
}
