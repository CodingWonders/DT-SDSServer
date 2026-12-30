using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Sds.Server.Infrastructure;

/// <summary>
/// Binds a name from the route, with every character the client escaped. ASP.NET Core decodes all
/// escapes of a path except <c>%2F</c>, so a plain route parameter gets "A%2FB" for the name "A/B".
/// Use it for names that may contain a slash, such as the driver groups made for several models.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class RouteNameAttribute : ModelBinderAttribute
{
    /// <summary>Creates the attribute.</summary>
    public RouteNameAttribute() : base(typeof(RouteNameBinder)) => BindingSource = BindingSource.Path;
}

/// <summary>Model binder of <see cref="RouteNameAttribute"/>.</summary>
public sealed class RouteNameBinder : IModelBinder
{
    /// <inheritdoc />
    public Task BindModelAsync(ModelBindingContext bindingContext)
    {
        ArgumentNullException.ThrowIfNull(bindingContext);
        if (bindingContext.ActionContext.RouteData.Values[bindingContext.FieldName] is string value)
        {
            var target = bindingContext.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
            bindingContext.Result = ModelBindingResult.Success(Decode(value, target));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Decodes a route value. "A/B" (sent as A%2FB) and a name that really contains "%2F" (sent as
    /// A%252FB) give the same route value, so the segment is looked up in the address as it was sent.
    /// </summary>
    internal static string Decode(string value, string? rawTarget)
    {
        if (!value.Contains("%2F", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var decoded = Slashes(value);
        var path = (rawTarget ?? string.Empty).Split('?', 2)[0];
        return path.Split('/').Select(Uri.UnescapeDataString).FirstOrDefault(s => Slashes(s) == decoded) ?? decoded;
    }

    private static string Slashes(string text) => text.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
}
