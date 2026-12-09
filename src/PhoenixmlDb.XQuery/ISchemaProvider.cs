using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.XQuery;

/// <summary>
/// Provides schema awareness to the XQuery and XSLT engines. Public extension point —
/// callers can substitute their own implementation (RelaxNG, Schematron-derived, in-memory,
/// dynamic) by passing it to the <see cref="Execution.QueryEngine"/> constructor.
/// </summary>
/// <remarks>
/// <para>
/// The default implementation, <see cref="XsdSchemaProvider"/>, ships in this package and
/// is registered automatically by <see cref="Execution.QueryEngine"/>. Together they provide
/// the XQuery 3.1 "Schema-Aware Conformance" features:
/// </para>
/// <list type="bullet">
///   <item><description><c>validate</c> expressions (<c>validate strict { ... }</c>)</description></item>
///   <item><description><c>schema-element()</c> and <c>schema-attribute()</c> type tests</description></item>
///   <item><description><c>import schema</c> prolog declarations</description></item>
///   <item><description>Typed node annotations (elements/attributes annotated with their XSD type)</description></item>
///   <item><description>Full XSD type hierarchy for <c>instance of</c> and <c>treat as</c></description></item>
/// </list>
/// <para>
/// Implement this interface to back schema processing with a non-XSD schema language, an
/// in-memory schema, or a custom resolution strategy. The engine calls in at compile time
/// (for static type checks) and at execution time (for validation and type annotation).
/// </para>
/// <para>
/// Passing <c>null</c> for <c>schemaProvider</c> opts out of schema features entirely —
/// every <c>schema-element/attribute</c> reference becomes XPST0008 and every <c>validate</c>
/// raises XQDY0027. This is rare; intended for size-constrained embedded scenarios.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Default — XsdSchemaProvider auto-registered, no schemas loaded yet.
/// var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
///
/// // Pre-load schemas via the default provider:
/// var xsd = new XsdSchemaProvider("catalog.xsd");
/// var engine2 = new QueryEngine(nodeProvider: store, documentResolver: store, schemaProvider: xsd);
///
/// // Custom implementation:
/// var engine3 = new QueryEngine(nodeProvider: store, documentResolver: store, schemaProvider: new MyRelaxNgProvider());
/// </code>
/// </example>
/// <seealso cref="XsdSchemaProvider"/>
/// <seealso cref="Execution.QueryEngine"/>
/// <seealso cref="IDocumentResolver"/>
public interface ISchemaProvider
{
    // ──────────────────────────────────────────────
    //  Schema loading
    // ──────────────────────────────────────────────

    /// <summary>
    /// Imports a schema namespace, corresponding to the XQuery <c>import schema</c> declaration.
    /// </summary>
    /// <param name="targetNamespace">
    /// The target namespace of the schema to import. An empty string represents the no-namespace schema.
    /// </param>
    /// <param name="locationHints">
    /// Optional location hints (URIs) for the schema document(s), from the <c>at</c> clause.
    /// </param>
    /// <exception cref="SchemaException">
    /// Thrown if the schema cannot be loaded or contains errors (maps to XQST0059).
    /// </exception>
    void ImportSchema(string targetNamespace, IReadOnlyList<string>? locationHints = null);

    /// <summary>
    /// <see cref="ImportSchema(string, IReadOnlyList{string}?)"/> under a resource policy: the
    /// location hints have already been authorised, and every further document the schema pulls
    /// in (<c>xs:include</c>, <c>xs:import</c>, <c>xs:redefine</c>) must be checked against
    /// <paramref name="policy"/> for import access. The default ignores the policy, so a custom
    /// provider that fetches such documents must override this.
    /// </summary>
    void ImportSchema(string targetNamespace, IReadOnlyList<string>? locationHints, Security.ResourcePolicy? policy)
        => ImportSchema(targetNamespace, locationHints);

    /// <summary>
    /// <see cref="ImportSchema(string, IReadOnlyList{string}?, Security.ResourcePolicy?)"/> for
    /// an import that a module makes: <paramref name="importingModule"/> is the URI the
    /// stylesheet or query module that holds the import was loaded at, or null when not known.
    /// A provider that asks the host's resolver for the schema documents passes it on as
    /// <see cref="Security.ResourceRequest.ModuleUri"/>. The default takes no notice of it.
    /// </summary>
    void ImportSchema(string targetNamespace, IReadOnlyList<string>? locationHints, Security.ResourcePolicy? policy,
        Uri? importingModule)
        => ImportSchema(targetNamespace, locationHints, policy);

    /// <summary>
    /// Adds a schema given as text, for a schema written inline (XSLT's <c>xsl:import-schema</c>
    /// with an <c>xs:schema</c> child) or one the host holds in memory.
    /// </summary>
    /// <param name="targetNamespace">The namespace the schema must declare; empty for none.</param>
    /// <param name="schemaText">The schema document.</param>
    /// <param name="baseUri">
    /// Where the text is from, for resolving a relative <c>schemaLocation</c> in it; null when it
    /// has no location, and such a reference then fails.
    /// </param>
    /// <param name="policy">
    /// Checked for import access for every document the text refers to; null for no restriction.
    /// </param>
    /// <exception cref="SchemaException">The schema cannot be loaded (XQST0059).</exception>
    /// <exception cref="NotSupportedException">The default: this provider takes no schema text.</exception>
    void AddSchemaText(string targetNamespace, string schemaText, Uri? baseUri, Security.ResourcePolicy? policy)
        => throw new NotSupportedException("This schema provider does not take a schema as text.");

    /// <summary>
    /// <see cref="AddSchemaText(string, string, Uri?, Security.ResourcePolicy?)"/> for a schema
    /// that a module holds: <paramref name="importingModule"/> is the URI that module was
    /// loaded at, passed to the host's resolver with each document the text refers to.
    /// </summary>
    void AddSchemaText(string targetNamespace, string schemaText, Uri? baseUri, Security.ResourcePolicy? policy,
        Uri? importingModule)
        => AddSchemaText(targetNamespace, schemaText, baseUri, policy);

    /// <summary>
    /// Whether a node annotated with the schema type <paramref name="typeAnnotation"/> and
    /// holding <paramref name="stringValue"/> has a typed value that contains an xs:IDREF, which
    /// gives the node the is-idrefs property fn:idref looks for (XDM 3.1 §5.6). True for a type
    /// derived from xs:IDREF or xs:IDREFS, and for a list or union type when one of the values
    /// validates as an IDREF. The default knows no schema types and answers false.
    /// </summary>
    bool HasIdrefTypedValue(Xdm.XdmTypeName typeAnnotation, string stringValue) => false;

    /// <summary>
    /// Asks the provider to let no single match of a schema <c>pattern</c> facet run longer than
    /// <paramref name="timeout"/>, if it does not already hold a tighter limit. The engine calls
    /// this for a query that runs with
    /// <see cref="Execution.QueryExecutionLimits.RegexMatchTimeout"/>. The default does nothing,
    /// so a custom provider that matches patterns must override it to be covered by that limit.
    /// <see cref="XsdSchemaProvider"/> lowers its limit for every later query or transformation
    /// that uses it (see <see cref="XsdSchemaProvider.PatternMatchTimeout"/>).
    /// </summary>
    void LimitPatternMatchTime(TimeSpan timeout) { }

    // ──────────────────────────────────────────────
    //  Type hierarchy
    // ──────────────────────────────────────────────

    /// <summary>
    /// Determines whether <paramref name="actualType"/> is a subtype of <paramref name="requiredType"/>
    /// in the XSD type derivation hierarchy.
    /// </summary>
    /// <remarks>
    /// This is the core type subsumption check used by <c>instance of</c>, <c>treat as</c>,
    /// and function argument coercion. The implementation must cover the full XSD 1.1 type
    /// hierarchy including built-in types, restriction, extension, union, and list derivation.
    /// </remarks>
    /// <param name="actualType">The type to check.</param>
    /// <param name="requiredType">The type to check against.</param>
    /// <returns><c>true</c> if <paramref name="actualType"/> is equal to or derived from <paramref name="requiredType"/>.</returns>
    bool IsSubtypeOf(XdmTypeName actualType, XdmTypeName requiredType);

    // ──────────────────────────────────────────────
    //  Element and attribute declarations
    // ──────────────────────────────────────────────

    /// <summary>
    /// Checks whether a global element declaration exists in the in-scope schema definitions,
    /// corresponding to the <c>schema-element(Name)</c> type test.
    /// </summary>
    /// <param name="name">The element QName to look up.</param>
    /// <returns><c>true</c> if the element is declared in a loaded schema.</returns>
    bool HasElementDeclaration(XdmQName name);

    /// <summary>
    /// Checks whether a global attribute declaration exists in the in-scope schema definitions,
    /// corresponding to the <c>schema-attribute(Name)</c> type test.
    /// </summary>
    /// <param name="name">The attribute QName to look up.</param>
    /// <returns><c>true</c> if the attribute is declared in a loaded schema.</returns>
    bool HasAttributeDeclaration(XdmQName name);

    /// <summary>
    /// Returns the declared type name for a global element declaration.
    /// </summary>
    /// <param name="name">The element QName.</param>
    /// <returns>The XSD type name, or <c>null</c> if the element is not declared.</returns>
    XdmTypeName? GetElementType(XdmQName name);

    /// <summary>
    /// Returns the declared type name for a global attribute declaration.
    /// </summary>
    /// <param name="name">The attribute QName.</param>
    /// <returns>The XSD type name, or <c>null</c> if the attribute is not declared.</returns>
    XdmTypeName? GetAttributeType(XdmQName name);

    /// <summary>
    /// String-URI overload of <see cref="HasElementDeclaration(XdmQName)"/>. Preferred when the
    /// caller has the namespace URI directly (rather than going through a <see cref="NamespaceId"/>),
    /// since <see cref="NamespaceId"/> is not always reversible to a URI.
    /// </summary>
    bool HasElementDeclaration(string namespaceUri, string localName)
        => HasElementDeclaration(new XdmQName(NamespaceId.None, localName));

    /// <summary>
    /// Casts a lexical value to a SCHEMA-DEFINED simple type, for <c>cast as</c> /
    /// <c>castable as</c> against a type an imported schema declares rather than a built-in
    /// XSD type.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the schema declares <paramref name="localName"/> in
    /// <paramref name="namespaceUri"/> as a simple type AND the lexical value satisfies it
    /// (including every facet — pattern, enumeration, length, bounds). <c>false</c> if the
    /// value does not satisfy the type. Throws only if the TYPE ITSELF is unusable — absent,
    /// or complex rather than simple — because "no such type" is a static error (XPST0051)
    /// while "value does not match" is an ordinary castable=false.
    /// </returns>
    /// <remarks>
    /// Kept on the provider rather than in the engine because facet validation is precisely
    /// what an XSD implementation already does; the engine has no facet machinery and should
    /// not grow one.
    /// </remarks>
    /// <summary>
    /// <see cref="TryCastToSchemaSimpleType(string?, string, string)"/> for a namespace-sensitive
    /// type (one derived from xs:QName or xs:NOTATION), whose lexical form has a prefix to resolve
    /// against <paramref name="resolvePrefix"/>. The default ignores the resolver.
    /// </summary>
    bool TryCastToSchemaSimpleType(string? namespaceUri, string localName, string lexicalValue, Func<string, string?>? resolvePrefix)
        => TryCastToSchemaSimpleType(namespaceUri, localName, lexicalValue);

    bool TryCastToSchemaSimpleType(string? namespaceUri, string localName, string lexicalValue)
        => throw new SchemaException("XPST0051",
            $"Schema-defined type '{{{namespaceUri}}}{localName}' cannot be used as a cast target: " +
            "this schema provider does not support schema-defined simple types.");

    /// <summary>
    /// Describes a simple type declared by an imported schema, for matching a value against it as
    /// a SequenceType item type (<c>instance of</c>, <c>typeswitch</c>, function signatures).
    /// Null when no imported schema declares a simple type of that name.
    /// </summary>
    SchemaSimpleType? GetSchemaSimpleType(string? namespaceUri, string localName) => null;

    /// <summary>
    /// The items a lexical value has as an instance of a schema-defined LIST type: one per
    /// token, each as the list's item type. Null when the type is not a list this provider can
    /// build items for (the caller then keeps the lexical form). The value is assumed valid.
    /// </summary>
    object?[]? GetSchemaListItems(string? namespaceUri, string localName, string lexicalValue) => null;

    /// <summary>
    /// The local names of the global simple types imported schemas declare in a namespace. Each
    /// has a constructor function of the same name (XQuery 3.1 §3.18.4). Empty by default.
    /// </summary>
    IEnumerable<string> GetSchemaSimpleTypeNames(string? namespaceUri) => [];

    /// <summary>
    /// Whether the schema-defined simple type <paramref name="localName"/> is derived, in one
    /// step or several, from the schema-defined type <paramref name="baseLocalName"/>. False
    /// for a type and itself, and by default.
    /// </summary>
    bool IsSchemaSimpleTypeDerivedFrom(string? namespaceUri, string localName, string? baseNamespaceUri, string baseLocalName) => false;

    /// <summary>Whether an imported schema declares a global type (simple or complex) of this name.</summary>
    bool HasSchemaType(string? namespaceUri, string localName) => false;

    /// <summary>String-URI overload of <see cref="HasAttributeDeclaration(XdmQName)"/>.</summary>
    bool HasAttributeDeclaration(string namespaceUri, string localName)
        => HasAttributeDeclaration(new XdmQName(NamespaceId.None, localName));

    /// <summary>String-URI overload of <see cref="GetElementType(XdmQName)"/>.</summary>
    XdmTypeName? GetElementType(string namespaceUri, string localName)
        => GetElementType(new XdmQName(NamespaceId.None, localName));

    /// <summary>String-URI overload of <see cref="GetAttributeType(XdmQName)"/>.</summary>
    XdmTypeName? GetAttributeType(string namespaceUri, string localName)
        => GetAttributeType(new XdmQName(NamespaceId.None, localName));

    /// <summary>String-URI overload of <see cref="MatchesSchemaElement(XdmElement, XdmQName)"/>.</summary>
    bool MatchesSchemaElement(XdmElement element, string declarationNamespaceUri, string declarationLocalName)
        => MatchesSchemaElement(element, new XdmQName(NamespaceId.None, declarationLocalName));

    /// <summary>String-URI overload of <see cref="MatchesSchemaAttribute(XdmAttribute, XdmQName)"/>.</summary>
    bool MatchesSchemaAttribute(XdmAttribute attribute, string declarationNamespaceUri, string declarationLocalName)
        => MatchesSchemaAttribute(attribute, new XdmQName(NamespaceId.None, declarationLocalName));

    /// <summary>
    /// Whether an element with this expanded name and type annotation matches
    /// <c>schema-element(declaration)</c>: it has the declaration's name or substitutes for it, and
    /// its type annotation is the declared type or derived from it. Names are compared by URI:
    /// a node's <see cref="NamespaceId"/> belongs to its store and means nothing to the provider.
    /// </summary>
    bool MatchesSchemaElement(string elementNamespaceUri, string elementLocalName, XdmTypeName typeAnnotation,
        string declarationNamespaceUri, string declarationLocalName) => false;

    /// <summary>
    /// Whether an attribute with this expanded name and type annotation matches
    /// <c>schema-attribute(declaration)</c>. Names are compared by URI.
    /// </summary>
    bool MatchesSchemaAttribute(string attributeNamespaceUri, string attributeLocalName, XdmTypeName typeAnnotation,
        string declarationNamespaceUri, string declarationLocalName) => false;

    /// <summary>
    /// Checks whether an element matches a <c>schema-element(Name)</c> test.
    /// An element matches if it has the same name as the declaration (or a name in its
    /// substitution group) and its type annotation is the declared type or a subtype.
    /// </summary>
    /// <param name="element">The element node to test.</param>
    /// <param name="declarationName">The element declaration name from the schema-element() test.</param>
    /// <returns><c>true</c> if the element matches the schema-element() test.</returns>
    bool MatchesSchemaElement(XdmElement element, XdmQName declarationName);

    /// <summary>
    /// Whether the global element declaration of this name is nillable: schema-element(N) does
    /// not match a nilled element whose declaration is not (XPath 3.1 §2.5.5.3). True when no
    /// such declaration is known.
    /// </summary>
    bool IsNillableElementDeclaration(string? namespaceUri, string localName) => true;

    /// <summary>
    /// Checks whether an attribute matches a <c>schema-attribute(Name)</c> test.
    /// An attribute matches if it has the declared name and its type annotation is
    /// the declared type or a subtype.
    /// </summary>
    /// <param name="attribute">The attribute node to test.</param>
    /// <param name="declarationName">The attribute declaration name from the schema-attribute() test.</param>
    /// <returns><c>true</c> if the attribute matches the schema-attribute() test.</returns>
    bool MatchesSchemaAttribute(XdmAttribute attribute, XdmQName declarationName);

    // ──────────────────────────────────────────────
    //  Validation
    // ──────────────────────────────────────────────

    /// <summary>
    /// Validates a node tree against the loaded schemas, corresponding to the
    /// <c>validate</c> expression.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Returns a deep copy of the input node tree with <see cref="XdmElement.TypeAnnotation"/>
    /// and <see cref="XdmAttribute.TypeAnnotation"/> populated from the schema. The original
    /// node tree is not modified.
    /// </para>
    /// <para>
    /// The validation mode determines behavior:
    /// <list type="bullet">
    ///   <item><description><see cref="ValidationMode.Strict"/> — the element must have a global declaration.</description></item>
    ///   <item><description><see cref="ValidationMode.Lax"/> — validate if a declaration exists, pass through if not.</description></item>
    ///   <item><description><see cref="ValidationMode.Type"/> — validate against a specific named type.</description></item>
    /// </list>
    /// </para>
    /// </remarks>
    /// <param name="node">The document or element node to validate.</param>
    /// <param name="mode">The validation mode (strict, lax, or type).</param>
    /// <param name="typeNamespaceUri">
    /// For <see cref="ValidationMode.Type"/>, the namespace URI of the target type.
    /// Null for strict and lax modes.
    /// </param>
    /// <param name="typeLocalName">
    /// For <see cref="ValidationMode.Type"/>, the local name of the target type.
    /// Null for strict and lax modes.
    /// </param>
    /// <returns>A validated copy of the node tree with type annotations applied.</returns>
    /// <exception cref="SchemaValidationException">
    /// Thrown if validation fails (maps to XQDY0027 for strict/lax, XQDY0027 for type).
    /// </exception>
    XdmNode Validate(XdmNode node, ValidationMode mode, string? typeNamespaceUri = null, string? typeLocalName = null);

    /// <summary>
    /// Validates a node tree against the loaded schemas, serializing it WITH its markup —
    /// child elements, attributes, text — through <paramref name="nodeProvider"/>, which is what
    /// resolves a node's children. The <c>validate</c> expression takes this route.
    /// </summary>
    /// <remarks>
    /// The overload without a provider cannot reach a node's children, and validated an element's
    /// start tag wrapped around its string value instead, so a schema requiring a child element
    /// rejected a valid instance and structure constraints were never checked (#40). The default
    /// implementation serializes the node and hands it to <see cref="ValidateXml"/>, returning the
    /// node unchanged; implementations may override to return an annotated copy.
    /// </remarks>
    XdmNode Validate(XdmNode node, INodeProvider nodeProvider, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(nodeProvider);
        ValidateXml(Functions.SerializeFunction.SerializeNodeToXml(node, nodeProvider), mode, typeNamespaceUri, typeLocalName);
        return node;
    }

    /// <summary>
    /// Validates already-serialized XML content against the loaded schemas. Convenience
    /// overload for callers (notably <c>xsl:result-document</c>) that have a string in hand
    /// rather than an in-memory XDM tree. Throws <see cref="SchemaValidationException"/>
    /// (XQDY0027) on validation failure. Default implementation parses the content and
    /// delegates to the node-based <see cref="Validate(XdmNode, ValidationMode, string?, string?)"/> via a minimal XdmNode adapter;
    /// implementations are encouraged to override with a more direct path.
    /// </summary>
    void ValidateXml(string xmlContent, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null)
    {
        ArgumentNullException.ThrowIfNull(xmlContent);
        // Default: parse the content into an XDM document via a throwaway store, then
        // delegate to the node-based Validate(XdmNode,...). Providers with a more direct
        // schema-validating reader path (e.g. XsdSchemaProvider) override this. A malformed
        // string surfaces as XQDY0027 rather than an unhandled XmlException so callers see
        // the same validation-failure contract regardless of provider.
        XdmDocument document;
        try
        {
            document = new XdmDocumentStore().LoadFromString(xmlContent);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new SchemaValidationException("XQDY0027",
                $"Validation failed: {ex.Message}", ex);
        }

        Validate(document, mode, typeNamespaceUri, typeLocalName);
    }

    /// <summary>
    /// Fragment-mode counterpart of <see cref="ValidateXml"/>. Validates an XML fragment
    /// (single element or sequence of nodes — not a complete document) against the loaded
    /// schemas. Used by XSLT for per-element / per-attribute / per-copy validation where
    /// no surrounding document declaration exists. Default falls back to <see cref="ValidateXml"/>.
    /// </summary>
    /// <param name="xmlFragment">The XML fragment to validate.</param>
    /// <param name="mode">Validation mode.</param>
    /// <param name="typeNamespaceUri">Optional namespace URI for type-mode validation.</param>
    /// <param name="typeLocalName">Optional local name for type-mode validation.</param>
    /// <param name="inScopeNamespaces">Optional prefix→URI bindings that should be visible
    /// to the fragment without being explicitly declared inside it. Required when the
    /// fragment uses prefixed names whose declarations live on an enclosing element that
    /// the caller cannot include in the fragment text.</param>
    void ValidateXmlFragment(string xmlFragment, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null,
        IReadOnlyDictionary<string, string>? inScopeNamespaces = null)
        => ValidateXml(xmlFragment, mode, typeNamespaceUri, typeLocalName);

    /// <summary>
    /// Validates an XML string against the loaded schemas AND returns a freshly built
    /// XDM tree whose elements and attributes carry <see cref="XdmElement.TypeAnnotation"/>
    /// / <see cref="XdmAttribute.TypeAnnotation"/> populated from the schema.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The new tree is registered in <paramref name="builder"/> so it participates in
    /// the caller's node store and namespace interning. Returns <c>null</c> when the
    /// provider doesn't support an annotating parse — the caller should then fall back
    /// to the unannotated original node from the <c>validate</c> expression body.
    /// </para>
    /// <para>
    /// The default implementation returns null. Built-in providers (e.g.
    /// <c>XsdSchemaProvider</c>) override to drive a schema-validating XmlReader through
    /// <c>XmlDocumentParser.Parse(reader, uri, schemas)</c>, which populates
    /// <see cref="XdmElement.TypeAnnotation"/> from <c>SchemaInfo.SchemaType</c>.
    /// </para>
    /// </remarks>
    /// <param name="xmlContent">The XML markup to validate and annotate.</param>
    /// <param name="builder">Node store / ID allocator the resulting tree is registered in.</param>
    /// <param name="mode">Validation mode (strict, lax, or type).</param>
    /// <param name="typeNamespaceUri">Optional namespace URI for type-mode validation.</param>
    /// <param name="typeLocalName">Optional local name for type-mode validation.</param>
    /// <returns>The annotated document node, or null if annotation is unsupported.</returns>
    /// <exception cref="SchemaValidationException">
    /// Thrown if validation fails (XQDY0027).
    /// </exception>
    Xdm.Nodes.XdmNode? ValidateAndAnnotate(string xmlContent, INodeBuilder builder, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null)
        => null;

    /// <summary>
    /// <see cref="ValidateAndAnnotate"/> for the validation of an element, as opposed to a
    /// document: the constraints on a document as a whole are not applied, so the same ID
    /// twice, or an IDREF to no ID, in the element does not make it invalid (XQuery 3.1
    /// §3.21.2, XSLT 3.0 §25.4.1). The default applies them, as
    /// <see cref="ValidateAndAnnotate"/> does.
    /// </summary>
    Xdm.Nodes.XdmNode? ValidateElementAndAnnotate(string xmlContent, INodeBuilder builder, ValidationMode mode,
        string? typeNamespaceUri = null, string? typeLocalName = null)
        => ValidateAndAnnotate(xmlContent, builder, mode, typeNamespaceUri, typeLocalName);
}

/// <summary>
/// Validation mode for the <c>validate</c> expression.
/// </summary>
public enum ValidationMode
{
    /// <summary>
    /// <c>validate strict { ... }</c> — the element must match a global element declaration.
    /// This is the default mode when no keyword is specified.
    /// </summary>
    Strict,

    /// <summary>
    /// <c>validate lax { ... }</c> — validate if a declaration is found, pass through if not.
    /// </summary>
    Lax,

    /// <summary>
    /// <c>validate type T { ... }</c> — validate against the named type <c>T</c>.
    /// </summary>
    Type
}

/// <summary>
/// Thrown when a schema cannot be loaded or compiled.
/// Maps to XQuery error code XQST0059.
/// </summary>
public class SchemaException : Exception
{
    public string ErrorCode { get; }

    public SchemaException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public SchemaException(string errorCode, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }
}

/// <summary>
/// Thrown when schema validation fails during a <c>validate</c> expression.
/// Maps to XQuery error code XQDY0027. It is an <see cref="Functions.XQueryException"/>, so a
/// query's <c>try</c>/<c>catch</c> can match it by code; it used to be a bare exception, which
/// no XQuery <c>catch</c> clause could name.
/// </summary>
public class SchemaValidationException : Functions.XQueryException
{
    public SchemaValidationException(string errorCode, string message)
        : base(errorCode, message)
    {
    }

    public SchemaValidationException(string errorCode, string message, Exception innerException)
        : base(errorCode, message, innerException)
    {
    }
}

/// <summary>The variety of a schema-defined simple type (XSD Part 2 §2.5.1).</summary>
public enum SchemaSimpleTypeVariety
{
    Atomic,
    List,
    Union,
}

/// <summary>A reference to a simple type: a built-in (XSD namespace) or one an imported schema declares.</summary>
public sealed record SchemaTypeReference(string? NamespaceUri, string LocalName, bool IsBuiltIn);

/// <summary>
/// A schema-defined simple type, as <see cref="ISchemaProvider.GetSchemaSimpleType"/> reports it:
/// its variety and, for a union, its member types in declaration order.
/// </summary>
public sealed record SchemaSimpleType(
    string? NamespaceUri,
    string LocalName,
    SchemaSimpleTypeVariety Variety,
    IReadOnlyList<SchemaTypeReference> MemberTypes)
{
    /// <summary>For an atomic type, the local name of the nearest built-in type it restricts.</summary>
    public string? BuiltInBaseLocalName { get; init; }

    /// <summary>
    /// For a union: whether it is a pure union — not derived by restriction, with every member
    /// atomic or itself a pure union. Only a pure union may be used as an item type (XQuery 3.1
    /// §2.5.5.2); any other union is XPST0051 there, though it remains a valid cast target.
    /// </summary>
    public bool IsPureUnion { get; init; }

    /// <summary>
    /// Whether the type is derived by restriction from another schema-defined type, and so may
    /// carry facets of its own (a pattern on a union, say) beyond those of its members or items.
    /// </summary>
    public bool IsDerivedByRestriction { get; init; }

    /// <summary>For a list type, its item type; null for an anonymous item type or another variety.</summary>
    public SchemaTypeReference? ListItemType { get; init; }
}
