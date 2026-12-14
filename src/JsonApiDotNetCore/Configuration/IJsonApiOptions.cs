using System.Data;
using System.Text.Json;
using JsonApiDotNetCore.Controllers;
using JsonApiDotNetCore.Errors;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Resources.Annotations;
using JsonApiDotNetCore.Serialization.Objects;

namespace JsonApiDotNetCore.Configuration;

/// <summary>
/// Global options that configure the behavior of JsonApiDotNetCore.
/// </summary>
public interface IJsonApiOptions
{
    /// <summary>
    /// The URL prefix to use for exposed endpoints.
    /// </summary>
    /// <example>
    /// <code><![CDATA[
    /// options.Namespace = "api/shopping";
    /// ]]></code>
    /// </example>
    string? Namespace { get; }

    /// <summary>
    /// Specifies the default set of allowed capabilities on JSON:API attributes. Defaults to <see cref="AttrCapabilities.All" />. This setting can be
    /// overruled per attribute using <see cref="AttrAttribute.Capabilities" />.
    /// </summary>
    AttrCapabilities DefaultAttrCapabilities { get; }

    /// <summary>
    /// Specifies the default set of allowed capabilities on JSON:API to-one relationships. Defaults to <see cref="HasOneCapabilities.All" />. This setting
    /// can be overruled per relationship using <see cref="HasOneAttribute.Capabilities" />.
    /// </summary>
    HasOneCapabilities DefaultHasOneCapabilities { get; }

    /// <summary>
    /// Specifies the default set of allowed capabilities on JSON:API to-many relationships. Defaults to <see cref="HasManyCapabilities.All" />. This setting
    /// can be overruled per relationship using <see cref="HasManyAttribute.Capabilities" />.
    /// </summary>
    HasManyCapabilities DefaultHasManyCapabilities { get; }

    /// <summary>
    /// Whether to include a 'jsonapi' object in responses, which contains the highest JSON:API version supported. <c>false</c> by default.
    /// </summary>
    bool IncludeJsonApiVersion { get; }

    /// <summary>
    /// Whether to include <see cref="Exception" /> stack traces in <see cref="ErrorObject.Meta" /> responses. <c>false</c> by default.
    /// </summary>
    bool IncludeExceptionStackTraceInErrors { get; }

    /// <summary>
    /// Whether to include the request body in <see cref="Document.Meta" /> responses when it is invalid. <c>false</c> by default.
    /// </summary>
    bool IncludeRequestBodyInErrors { get; }

    /// <summary>
    /// Whether to use relative links for all resources. <c>false</c> by default.
    /// </summary>
    /// <example>
    /// <code><![CDATA[
    /// options.UseRelativeLinks = true;
    /// ]]></code>
    /// <code><![CDATA[
    /// {
    ///   "type": "articles",
    ///   "id": "4309",
    ///   "relationships": {
    ///      "author": {
    ///        "links": {
    ///          "self": "/api/shopping/articles/4309/relationships/author",
    ///          "related": "/api/shopping/articles/4309/author"
    ///        }
    ///      }
    ///   }
    /// }
    /// ]]></code>
    /// </example>
    bool UseRelativeLinks { get; }

    /// <summary>
    /// Configures which links to write in the <see cref="Serialization.Objects.TopLevelLinks" /> object. Defaults to <see cref="LinkTypes.All" />. This
    /// setting can be overruled per resource type by adding <see cref="ResourceLinksAttribute" /> on the class definition of a resource.
    /// </summary>
    LinkTypes TopLevelLinks { get; }

    /// <summary>
    /// Configures which links to write in the <see cref="Serialization.Objects.ResourceLinks" /> object. Defaults to <see cref="LinkTypes.All" />. This
    /// setting can be overruled per resource type by adding <see cref="ResourceLinksAttribute" /> on the class definition of a resource.
    /// </summary>
    LinkTypes ResourceLinks { get; }

    /// <summary>
    /// Configures which links to write in the <see cref="Serialization.Objects.RelationshipLinks" /> object. Defaults to <see cref="LinkTypes.All" />. This
    /// setting can be overruled for all relationships per resource type by adding <see cref="ResourceLinksAttribute" /> on the class definition of a
    /// resource. This can be further overruled per relationship by setting <see cref="RelationshipAttribute.Links" />.
    /// </summary>
    LinkTypes RelationshipLinks { get; }

    /// <summary>
    /// Whether to include the total resource count in top-level meta objects. This requires an additional database query. <c>false</c> by default.
    /// </summary>
    bool IncludeTotalResourceCount { get; }

    /// <summary>
    /// The page size (10 by default) that is used when not specified in query string. Set to <c>null</c> to not use pagination by default. This setting can
    /// be overruled per relationship by setting <see cref="HasManyAttribute.DisablePagination" /> to <c>true</c>.
    /// </summary>
    PageSize? DefaultPageSize { get; }

    /// <summary>
    /// The maximum page size that can be used, or <c>null</c> for unconstrained (default).
    /// </summary>
    PageSize? MaximumPageSize { get; }

    /// <summary>
    /// The maximum page number that can be used, or <c>null</c> for unconstrained (default).
    /// </summary>
    PageNumber? MaximumPageNumber { get; }

    /// <summary>
    /// Whether ASP.NET ModelState validation is enabled. <c>true</c> by default.
    /// </summary>
    bool ValidateModelState { get; }

    /// <summary>
    /// Whether clients are allowed or required to provide IDs when creating resources. <see cref="ClientIdGenerationMode.Forbidden" /> by default. This
    /// setting can be overruled per resource type using <see cref="ResourceAttribute.ClientIdGeneration" />.
    /// </summary>
    ClientIdGenerationMode ClientIdGeneration { get; }

    /// <summary>
    /// Whether to produce an error on unknown query string parameters. <c>false</c> by default.
    /// </summary>
    bool AllowUnknownQueryStringParameters { get; }

    /// <summary>
    /// Whether to produce an error on unknown attribute and relationship keys in request bodies. <c>false</c> by default.
    /// </summary>
    bool AllowUnknownFieldsInRequestBody { get; }

    /// <summary>
    /// Determines whether legacy filter notation in query strings (such as =eq:, =like:, and =in:) is enabled. <c>false</c> by default.
    /// </summary>
    bool EnableLegacyFilterNotation { get; }

    /// <summary>
    /// Determines whether database queries select the individual members of a compound attribute when a sparse fieldset requests only some of them, such as
    /// ?fields[contacts]=address.city. <c>true</c> by default, which reduces the amount of data fetched, but relies on Entity Framework Core support for
    /// projecting individual members of complex types, which is buggy or unsupported for some combinations of query shapes, tracking behavior and database
    /// providers. Set to <c>false</c> to always fetch the entire compound attribute (omitted members are still left out of the response). Plain
    /// (non-compound) attributes are always selected individually, regardless of this setting.
    /// </summary>
    bool ProjectCompoundAttributeMembers { get; }

    /// <summary>
    /// Determines whether an <see cref="InvalidConfigurationException" /> is thrown at startup when problematic Entity Framework Core mappings are detected.
    /// Set to <c>false</c> to logs warnings instead. <c>true</c> by default.
    /// </summary>
    bool ThrowForProblematicEntityMappings { get; }

    /// <summary>
    /// Controls how many levels deep includes are allowed to be nested. For example, MaximumIncludeDepth=1 would allow ?include=articles but not
    /// ?include=articles.revisions. <c>null</c> by default, which means unconstrained.
    /// </summary>
    int? MaximumIncludeDepth { get; }

    /// <summary>
    /// Limits the maximum number of operations allowed per atomic:operations request. Defaults to 10. Set to <c>null</c> for unlimited.
    /// </summary>
    int? MaximumOperationsPerRequest { get; }

    /// <summary>
    /// Enables overriding the default isolation level for database transactions to balance between consistency and performance. Defaults to <c>null</c>,
    /// which leaves this up to Entity Framework Core to choose (and then it varies per database provider).
    /// </summary>
    IsolationLevel? TransactionIsolationLevel { get; }

    /// <summary>
    /// Lists the JSON:API extensions that are turned on. Empty by default, but if your project contains a controller that derives from
    /// <see cref="BaseJsonApiOperationsController" />, the <see cref="JsonApiMediaTypeExtension.AtomicOperations" /> extension is automatically added.
    /// </summary>
    /// <remarks>
    /// To implement a custom JSON:API extension, add it here and override <see cref="JsonApiContentNegotiator.GetPossibleMediaTypes" /> to indicate which
    /// combinations of extensions are available, depending on the current endpoint. Use <see cref="IJsonApiRequest.Extensions" /> to obtain the active
    /// extensions when implementing extension-specific logic.
    /// </remarks>
    IReadOnlySet<JsonApiMediaTypeExtension> Extensions { get; }

    /// <summary>
    /// Enables customizing the settings that are used by the <see cref="JsonSerializer" />.
    /// </summary>
    /// <example>
    /// The following example sets the naming convention to camel casing.
    /// <code><![CDATA[
    /// options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    /// options.SerializerOptions.DictionaryKeyPolicy = JsonNamingPolicy.CamelCase;
    /// ]]></code>
    /// </example>
    JsonSerializerOptions SerializerOptions { get; }

    /// <summary>
    /// Gets the settings used for deserializing request bodies. This value is based on <see cref="SerializerOptions" /> and is intended for internal use.
    /// </summary>
    JsonSerializerOptions SerializerReadOptions { get; }

    /// <summary>
    /// Gets the settings used for serializing response bodies. This value is based on <see cref="SerializerOptions" /> and is intended for internal use.
    /// </summary>
    JsonSerializerOptions SerializerWriteOptions { get; }
}
