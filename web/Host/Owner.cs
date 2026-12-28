using System.Security.Cryptography;
using System.Text;

internal sealed class Owner(string directory)
{
    private const string Cookie = "__Host-Fletch";
    private const string Xsrf = "__Host-XSRF-TOKEN";
    private readonly string _path = Path.Combine(directory, "pairing.txt");
    private readonly string _xsrf = RandomNumberGenerator.GetHexString(64);
    private readonly object _gate = new();
    private string? _code;
    private string? _session;
    private CancellationTokenSource? _expiry;

    public void Reset()
    {
        lock (_gate)
        {
            _session = null;
            _expiry?.Cancel();
            _expiry?.Dispose();
            _expiry = null;
            _code = RandomNumberGenerator.GetHexString(48);
            File.Delete(_path);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var writer = new StreamWriter(new FileStream(_path, options));
            writer.WriteLine(_code);
        }
    }

    private static bool Match(string? expected, string? value) =>
        expected != null && value?.Length == expected.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(value));

    private static CookieOptions Options(bool secret) =>
        new() { HttpOnly = secret, Secure = true, SameSite = SameSiteMode.Strict, Path = "/" };

    public bool MutationAllowed(HttpRequest request) =>
        Match(_xsrf, request.Cookies[Xsrf]) && Match(_xsrf, request.Headers["X-XSRF-TOKEN"]);

    public IResult Bootstrap(HttpContext context)
    {
        context.Response.Cookies.Append(Xsrf, _xsrf, Options(false));
        return Results.Ok(new { authenticated = Authorized(context, out _) });
    }

    public IResult Pair(HttpContext context, PairRequest request)
    {
        lock (_gate)
        {
            if (!Match(_code, request.Code))
                return Results.Unauthorized();
            File.Delete(_path);
            _code = null;
            _session = RandomNumberGenerator.GetHexString(64);
            _expiry = new CancellationTokenSource(TimeSpan.FromHours(8));
            context.Response.Cookies.Append(Cookie, _session, Options(true));
            return Results.NoContent();
        }
    }

    public bool Authorized(HttpContext context, out CancellationToken lifetime)
    {
        lock (_gate)
        {
            if (_expiry?.IsCancellationRequested == true)
                Reset();
            lifetime = _expiry?.Token ?? default;
            return Match(_session, context.Request.Cookies[Cookie]);
        }
    }

    public IResult Logout(HttpContext context)
    {
        lock (_gate)
        {
            if (!Authorized(context, out _))
                return Results.Unauthorized();
            Reset();
            context.Response.Cookies.Delete(Cookie, Options(true));
            return Results.NoContent();
        }
    }
}

internal record PairRequest(string Code);
