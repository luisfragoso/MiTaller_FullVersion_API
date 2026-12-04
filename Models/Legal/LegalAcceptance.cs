using System.ComponentModel.DataAnnotations;
using MiTaller.Models.Audit;
using MiTaller.Models.Auth;

namespace MiTaller.Models.Legal
{
    /// <summary>Evidence that a user accepted the role statements and legal documents of one version. Append-only.</summary>
    public class LegalAcceptance : INotAudited
    {
        public int Id { get; set; }
        public Guid UserId { get; set; }
        public UserType UserType { get; set; }
        [MaxLength(20)] public string Version { get; set; } = "";
        [MaxLength(5)] public string Language { get; set; } = "";
        /// <summary>Exact statements shown and checked, as JSON.</summary>
        public string AcceptedText { get; set; } = "";
        /// <summary>SHA-256 (hex) of AcceptedText.</summary>
        [MaxLength(64)] public string TextHash { get; set; } = "";
        [MaxLength(200)] public string SignedName { get; set; } = "";
        public DateTime AcceptedAtUtc { get; set; }
        [MaxLength(64)] public string? IpAddress { get; set; }
        [MaxLength(512)] public string? UserAgent { get; set; }
        [MaxLength(20)] public string? Platform { get; set; }
        [MaxLength(40)] public string? AppVersion { get; set; }
        [MaxLength(256)] public string? EmailedTo { get; set; }
    }
}
