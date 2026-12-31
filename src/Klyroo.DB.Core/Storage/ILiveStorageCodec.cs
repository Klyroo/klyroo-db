namespace Klyroo.DB;

/// <summary>
/// Changes what a storage keeps of each row, to encrypt or to compress it. Give it to an <see cref="EncodedLiveStorage"/>. The library has no codec of its own,
/// because where the key of an app is kept depends on its platform: the guide "Encrypt what is stored" has one to copy.
/// </summary>
/// <remarks>The database calls it outside its lock, one payload at a time. An exception is an answer: see <see cref="DecodeAsync"/>.</remarks>
public interface ILiveStorageCodec
{
    /// <summary>Encodes a payload before it is stored. When it throws, nothing is stored and <see cref="LiveDb.BackgroundError"/> says why.</summary>
    /// <param name="payload">The JSON of a row, in UTF-8.</param>
    /// <param name="context">
    /// What the payload is: the collection and the key of a row, or the place in a waiting write. The same text is given to <see cref="DecodeAsync"/>. Pass it to an
    /// authenticated cipher as associated data, so that a payload copied to another place is refused.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The bytes to store.</returns>
    ValueTask<byte[]> EncodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken);

    /// <summary>
    /// Gives back what <see cref="EncodeAsync"/> received. When it throws, because the key is another one for example, the row or the write is one that cannot be
    /// read: <see cref="CollectionOptions{T,TKey}.SchemaMismatchPolicy"/> decides.
    /// </summary>
    /// <param name="payload">The stored bytes.</param>
    /// <param name="context">What the payload is. See <see cref="EncodeAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The JSON of the row, in UTF-8.</returns>
    ValueTask<byte[]> DecodeAsync(ReadOnlyMemory<byte> payload, string context, CancellationToken cancellationToken);
}
