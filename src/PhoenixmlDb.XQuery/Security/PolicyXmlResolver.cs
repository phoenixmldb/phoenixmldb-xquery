using System.Xml;

namespace PhoenixmlDb.XQuery.Security;

/// <summary>
/// An <see cref="XmlResolver"/> for System.Xml readers and schema sets that fetches only what a
/// <see cref="ResourcePolicy"/> allows: external entities, external DTD subsets, and
/// <c>xs:include</c>/<c>xs:import</c> schema locations. <c>file:</c> resources are opened at
/// the canonical path the policy authorised; HTTP fetches re-authorise every redirect.
/// </summary>
/// <remarks>
/// For <see cref="ResourceAccessKind.ReadDocument"/>, a relative name in XML that has no absolute
/// base URI is not resolved against the current directory: <see cref="ResolveUri"/> returns it as a
/// relative URI, and <see cref="GetEntity"/> refuses it. On Windows, a path that depends on the
/// current drive or directory (<c>C:x</c>, <c>\x</c>) is refused in the same way.
/// </remarks>
public sealed class PolicyXmlResolver : XmlResolver
{
    private readonly ResourcePolicy _policy;
    private readonly ResourceAccessKind _access;
    private readonly ResourceCaller _caller;

    /// <summary>
    /// Creates a resolver checking every fetch against <paramref name="policy"/> for
    /// <paramref name="access"/> (ReadDocument for entities and DTDs, ImportStylesheet for schemas).
    /// </summary>
    public PolicyXmlResolver(ResourcePolicy policy, ResourceAccessKind access = ResourceAccessKind.ReadDocument)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _policy = policy;
        _access = access;
    }

    /// <summary>
    /// Creates a resolver for a load a module makes (<c>fn:parse-xml</c> of text with an
    /// external entity): the host's resolver is told who asks.
    /// </summary>
    internal PolicyXmlResolver(ResourcePolicy policy, ResourceAccessKind access, ResourceCaller caller) : this(policy, access)
        => _caller = caller;

    /// <inheritdoc />
    public override object? GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn)
    {
        ArgumentNullException.ThrowIfNull(absoluteUri);
        if (ofObjectToReturn != null && ofObjectToReturn != typeof(Stream) && ofObjectToReturn != typeof(object))
            throw new XmlException($"Unsupported entity type '{ofObjectToReturn}'");
        var document = _access == ResourceAccessKind.ReadDocument;
        if (document && !absoluteUri.IsAbsoluteUri)
            throw new ResourceAccessDeniedException(absoluteUri.OriginalString, _access,
                "it is a relative name and there is no base URI to resolve it against");
        // The host's own content first; with it, nothing is opened here. System.Xml knows the
        // entity by the URI it asked for, so that is its base whatever the host reports.
        if (ResourceGate.HostContent(_policy, absoluteUri.OriginalString, _caller, _access) is { } supplied)
            return supplied.OpenStream();
        // A document name is checked as the URI that is opened; its text is not resolved again.
        var authorized = document
            ? _policy.AuthorizeLocation(absoluteUri, _access, absoluteUri.OriginalString)
            : _policy.Authorize(absoluteUri.OriginalString, _access);
        if (authorized.IsFile)
            return AuthorizedFile.OpenRead(_policy, authorized, _access, absoluteUri.OriginalString);
        if (authorized.Scheme == Uri.UriSchemeHttp || authorized.Scheme == Uri.UriSchemeHttps)
            return HttpDocumentClient.OpenRead(authorized, target => _policy.IsAllowed(target, _access));
        throw new ResourceAccessDeniedException(absoluteUri.OriginalString, _access,
            $"scheme '{authorized.Scheme}' cannot be fetched");
    }

    /// <inheritdoc />
    public override Uri ResolveUri(Uri? baseUri, string? relativeUri)
    {
        if (_access == ResourceAccessKind.ReadDocument && !string.IsNullOrEmpty(relativeUri))
        {
            // Never the current directory: a name with no location stays relative, and
            // GetEntity refuses it.
            if (ResourcePolicy.ResolveDocumentName(relativeUri, baseUri) is { } located)
                return located;
            return Uri.TryCreate(relativeUri, UriKind.Relative, out var name)
                ? name
                : throw new XmlException($"The name '{relativeUri}' is not a URI or a path.");
        }
        // Resolve as System.Xml does, but a rooted path is a file, never a relative reference.
        if (relativeUri != null && ResourcePolicy.Resolve(relativeUri, baseUri) is { } resolved)
            return resolved;
        return base.ResolveUri(baseUri, relativeUri);
    }
}
