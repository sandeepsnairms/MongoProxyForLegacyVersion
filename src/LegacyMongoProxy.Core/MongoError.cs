using MongoDB.Bson;

namespace LegacyMongoProxy;

public sealed class MongoError(int code, string codeName, string message) : Exception(message)
{
    public int Code { get; } = code;
    public string CodeName { get; } = codeName;
    public BsonDocument ToDocument() => new()
    {
        { "ok", 0.0 }, { "code", Code }, { "codeName", CodeName }, { "errmsg", Message }
    };

    public static MongoError Unsupported(string feature) =>
        new(115, "CommandNotSupported", $"Read-only compatibility gateway does not support {feature}.");

    public static MongoError Invalid(string message) => new(9, "FailedToParse", message);
}
