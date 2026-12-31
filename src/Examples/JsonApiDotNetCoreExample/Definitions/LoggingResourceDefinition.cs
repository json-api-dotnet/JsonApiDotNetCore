using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Queries.Expressions;
using JsonApiDotNetCore.Resources;
using JsonApiDotNetCore.Resources.Annotations;

namespace JsonApiDotNetCoreExample.Definitions;

/// <summary>
/// Writes each callback to the console, so we can see in which order they execute.
/// </summary>
public abstract class LoggingResourceDefinition<TResource, TId> : IResourceDefinition<TResource, TId>
    where TResource : class, IIdentifiable<TId>
{
    private void Log([CallerMemberName] string method = "?")
    {
        string typeName = GetType().Name;
        string displayType = typeName[..typeName.IndexOf("TodoItemDefinition", StringComparison.Ordinal)];
        Console.WriteLine($"{method} on {displayType}");
    }

    public virtual IImmutableSet<IncludeElementExpression> OnApplyIncludes(IImmutableSet<IncludeElementExpression> existingIncludes)
    {
        Log();
        return existingIncludes;
    }

    public virtual FilterExpression? OnApplyFilter(FilterExpression? existingFilter)
    {
        Log();
        return existingFilter;
    }

    public virtual SortExpression? OnApplySort(SortExpression? existingSort)
    {
        Log();
        return existingSort;
    }

    public virtual PaginationExpression? OnApplyPagination(PaginationExpression? existingPagination)
    {
        Log();
        return existingPagination;
    }

    public virtual SparseFieldSetExpression? OnApplySparseFieldSet(SparseFieldSetExpression? existingSparseFieldSet)
    {
        Log();
        return existingSparseFieldSet;
    }

    public virtual QueryStringParameterHandlers<TResource>? OnRegisterQueryableHandlersForQueryStringParameters()
    {
        Log();
        return null;
    }

    public virtual IDictionary<string, object?>? GetMeta(TResource resource)
    {
        Log();
        return null;
    }

    public virtual Task OnPrepareWriteAsync(TResource resource, WriteOperationKind writeOperation, CancellationToken cancellationToken)
    {
        Log();
        return Task.CompletedTask;
    }

    public virtual Task<IIdentifiable?> OnSetToOneRelationshipAsync(TResource leftResource, HasOneAttribute hasOneRelationship, IIdentifiable? rightResourceId,
        WriteOperationKind writeOperation, CancellationToken cancellationToken)
    {
        Log();
        return Task.FromResult(rightResourceId);
    }

    public virtual Task OnSetToManyRelationshipAsync(TResource leftResource, HasManyAttribute hasManyRelationship, ISet<IIdentifiable> rightResourceIds,
        WriteOperationKind writeOperation, CancellationToken cancellationToken)
    {
        Log();
        return Task.CompletedTask;
    }

    public virtual Task OnAddToRelationshipAsync(TResource leftResource, HasManyAttribute hasManyRelationship, ISet<IIdentifiable> rightResourceIds,
        CancellationToken cancellationToken)
    {
        Log();
        return Task.CompletedTask;
    }

    public virtual Task OnRemoveFromRelationshipAsync(TResource leftResource, HasManyAttribute hasManyRelationship, ISet<IIdentifiable> rightResourceIds,
        CancellationToken cancellationToken)
    {
        Log();
        return Task.CompletedTask;
    }

    public virtual Task OnWritingAsync(TResource resource, WriteOperationKind writeOperation, CancellationToken cancellationToken)
    {
        Log();
        return Task.CompletedTask;
    }

    public virtual Task OnWriteSucceededAsync(TResource resource, WriteOperationKind writeOperation, CancellationToken cancellationToken)
    {
        Log();
        return Task.CompletedTask;
    }

    public virtual void OnDeserialize(TResource resource)
    {
        Log();
    }

    public virtual void OnSerialize(TResource resource)
    {
        Log();
    }
}
