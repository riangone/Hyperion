using System.ComponentModel.DataAnnotations;

namespace AiChatApp.Models;

public class UserPasskey
{
    public int Id { get; set; }

    [Required]
    public int UserId { get; set; }
    public User? User { get; set; }

    [Required]
    public byte[] CredentialId { get; set; } = Array.Empty<byte>();

    [Required]
    public byte[] PublicKey { get; set; } = Array.Empty<byte>();

    public byte[] UserHandle { get; set; } = Array.Empty<byte>();

    public uint SignatureCounter { get; set; }

    [MaxLength(50)]
    public string CredType { get; set; } = "public-key";

    public Guid AaGuid { get; set; }

    [MaxLength(100)]
    public string DeviceName { get; set; } = "Passkey";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime? LastUsedAt { get; set; }
}
