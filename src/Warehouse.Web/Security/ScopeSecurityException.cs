namespace Warehouse.Web.Security;

public class ScopeSecurityException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }

    public ScopeSecurityException(string message, int statusCode = 403, string errorCode = "FORBIDDEN")
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}
