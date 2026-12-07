namespace RepairSystem.Domain.Entities;

public sealed class ServiceRateSettings
{
    public int Id { get; private set; } = 1;
    public decimal InspectionFee { get; private set; }
    public decimal? LaborRate { get; private set; }
    public long Revision { get; private set; }

    public static ServiceRateSettings Create(decimal inspectionFee, decimal? laborRate = null)
    {
        var settings = new ServiceRateSettings();
        settings.Update(inspectionFee, laborRate);
        return settings;
    }

    public void Update(decimal inspectionFee, decimal? laborRate)
    {
        QuoteItem.ValidateMoney(inspectionFee, nameof(inspectionFee));
        if (inspectionFee <= 0) throw new ArgumentException("Inspection fee must be positive.");
        if (laborRate is decimal rate)
        {
            QuoteItem.ValidateMoney(rate, nameof(laborRate));
            if (rate <= 0) throw new ArgumentException("Standard labour rate must be positive.");
        }
        InspectionFee = inspectionFee;
        LaborRate = laborRate;
        Revision++;
    }
}
