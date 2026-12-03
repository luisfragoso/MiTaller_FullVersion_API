namespace MiTaller.DTO.Subscription
{
    public class SubscriptionStatusDto
    {
        public string Plan { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public bool InTrial { get; set; }
        public DateTime TrialEndsAt { get; set; }
        public int TrialDaysLeft { get; set; }
        public string? BillingPeriod { get; set; }
        public DateTime? CurrentPeriodEnd { get; set; }
        public DateTime? GraceEndsAt { get; set; }
        // Monthly card charge authorized in Mercado Pago; the next charge is at CurrentPeriodEnd (or trial end).
        public bool AutoRenew { get; set; }
        // An automatic charge was started at MP and not confirmed yet; the screen asks the API to check it.
        public bool AutoPending { get; set; }
        // Prices before IVA plus the totals actually charged.
        public decimal MonthlyPrice { get; set; }
        public decimal MonthlyTotal { get; set; }
        public decimal AnnualPrice { get; set; }
        public decimal AnnualTotal { get; set; }
        public decimal IvaRate { get; set; }
        public int FreeMaxEmployees { get; set; }
        public int FreeMaxVehiclesPerMonth { get; set; }
        public int Employees { get; set; }
        public int VehiclesThisMonth { get; set; }
    }
}
