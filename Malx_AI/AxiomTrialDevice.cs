using System;
using System.Security.Cryptography;
using System.Text;

namespace Malx_AI
{
    /// <summary>
    /// The value the desktop sends when it claims the free Axiom Cloud trial: a salted SHA-256 of
    /// the Windows machine id, so one computer gets one trial even across reinstalls. The raw
    /// machine id never leaves the PC, and the gateway hashes this value again before storing it.
    /// </summary>
    internal static class AxiomTrialDevice
    {
        private const string Salt = "axiom-trial-device:v1:";

        public static string? ComputeKey(string? machineId)
        {
            string? trimmed = machineId?.Trim();
            if (string.IsNullOrEmpty(trimmed))
                return null;
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(Salt + trimmed.ToLowerInvariant()));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }
}
