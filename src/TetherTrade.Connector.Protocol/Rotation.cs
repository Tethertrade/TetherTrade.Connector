using System.Security.Cryptography;
using System.Text;

namespace TetherTrade.Connector.Protocol;

/// <summary>
/// The data a rotation signs: this connector and agent, this session, the key being replaced and the key that replaces it. Bound to the session (the relay's own session id, which only this session knows) and to
/// both keys, so a captured message is of no use in another session, for another key, or to replace another key.
/// </summary>
public static class RotationData
{
    public const string Label = "tt-connector-rotate-v1";

    public static byte[] Build(string connectorId, string agentId, string sessionId, ReadOnlySpan<byte> currentPublicKey, ReadOnlySpan<byte> newPublicKey)
    {
        using var stream = new MemoryStream();
        ProofData.Write(stream, Encoding.UTF8.GetBytes(Label));
        ProofData.Write(stream, Encoding.UTF8.GetBytes(connectorId));
        ProofData.Write(stream, Encoding.UTF8.GetBytes(agentId));
        ProofData.Write(stream, Encoding.UTF8.GetBytes(sessionId));
        ProofData.Write(stream, currentPublicKey);
        ProofData.Write(stream, newPublicKey);
        return stream.ToArray();
    }
}

/// <summary>What the relay finds when it checks a <see cref="RotateKeyMessage"/> against the key it has for the agent.</summary>
public enum RotationCheck
{
    /// <summary>The new key is a P-256 key, differs from the current one, and both signatures verify.</summary>
    Valid,
    /// <summary>The message is not readable: a field that is not base64, or a public key that is not an ECDSA P-256 <c>SubjectPublicKeyInfo</c>.</summary>
    Malformed,
    /// <summary>The new key is the current one.</summary>
    Unchanged,
    /// <summary>The key being replaced did not sign it: not this agent's message.</summary>
    NotSignedByCurrentKey,
    /// <summary>The new key did not sign it: the sender does not hold the key it offers.</summary>
    NotSignedByNewKey,
}

/// <summary>Making and checking a key rotation (<see cref="FrameType.RotateKey"/>).</summary>
public static class KeyRotation
{
    /// <summary>The agent's side: signs <paramref name="next"/>'s public key with <paramref name="current"/> (and with <paramref name="next"/> itself).</summary>
    /// <param name="current">The identity the session was proved with: the key being replaced.</param>
    /// <param name="next">The new identity (a new key pair; the private key never leaves the machine).</param>
    /// <param name="connectorId">The agent's connector.</param>
    /// <param name="agentId">The agent.</param>
    /// <param name="sessionId">The relay's id of this session (<see cref="Welcome.SessionId"/>).</param>
    public static RotateKeyMessage Sign(AgentIdentity current, AgentIdentity next, string connectorId, string agentId, string sessionId)
    {
        var currentKey = current.Certificate.PublicKey.ExportSubjectPublicKeyInfo();
        var nextKey = next.Certificate.PublicKey.ExportSubjectPublicKeyInfo();
        var data = RotationData.Build(connectorId, agentId, sessionId, currentKey, nextKey);
        return new RotateKeyMessage(Convert.ToBase64String(nextKey), Convert.ToBase64String(current.Sign(data)), Convert.ToBase64String(next.Sign(data)));
    }

    /// <summary>The relay's side: checks the message against the key the platform has for the agent. <paramref name="newPublicKey"/> is the new key (DER) when the result is <see cref="RotationCheck.Valid"/>.</summary>
    /// <param name="message">What the agent sent.</param>
    /// <param name="currentPublicKey">The agent's key as the platform has it (DER <c>SubjectPublicKeyInfo</c>): the one that must have signed.</param>
    /// <param name="connectorId">The connector of the session.</param>
    /// <param name="agentId">The agent of the session.</param>
    /// <param name="sessionId">The session's id.</param>
    /// <param name="newPublicKey">The key that replaces it.</param>
    public static RotationCheck Verify(RotateKeyMessage message, ReadOnlySpan<byte> currentPublicKey, string connectorId, string agentId, string sessionId, out byte[] newPublicKey)
    {
        newPublicKey = [];
        byte[] key, signature, possession;
        try
        {
            key = Convert.FromBase64String(message.PublicKey);
            signature = Convert.FromBase64String(message.Signature);
            possession = Convert.FromBase64String(message.ProofOfPossession);
        }
        catch (FormatException) { return RotationCheck.Malformed; }
        if (signature.Length != 64 || possession.Length != 64 || !IsP256(key)) return RotationCheck.Malformed;
        if (key.AsSpan().SequenceEqual(currentPublicKey)) return RotationCheck.Unchanged;

        var data = RotationData.Build(connectorId, agentId, sessionId, currentPublicKey, key);
        if (!Verifies(currentPublicKey, data, signature)) return RotationCheck.NotSignedByCurrentKey;
        if (!Verifies(key, data, possession)) return RotationCheck.NotSignedByNewKey;
        newPublicKey = key;
        return RotationCheck.Valid;
    }

    /// <summary>Whether <paramref name="publicKey"/> is an ECDSA P-256 key as DER <c>SubjectPublicKeyInfo</c>: the only identity key the platform accepts.</summary>
    public static bool IsP256(ReadOnlySpan<byte> publicKey)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out var read);
            return read == publicKey.Length && key.KeySize == 256 && key.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7";
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException) { return false; }
    }

    private static bool Verifies(ReadOnlySpan<byte> publicKey, byte[] data, byte[] signature)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException) { return false; }
    }
}
