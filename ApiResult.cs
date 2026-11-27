namespace SharekhanLogin;

/// <summary>HTTP status, success flag (2xx) and raw body of a Sharekhan API call.</summary>
public sealed record ApiResult(int StatusCode, bool IsSuccess, string Body);
