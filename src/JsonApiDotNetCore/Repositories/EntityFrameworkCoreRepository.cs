using System.Collections;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using JetBrains.Annotations;
using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Diagnostics;
using JsonApiDotNetCore.Errors;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Queries;
using JsonApiDotNetCore.Queries.Expressions;
using JsonApiDotNetCore.Queries.QueryableBuilding;
using JsonApiDotNetCore.Resources;
using JsonApiDotNetCore.Resources.Annotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

namespace JsonApiDotNetCore.Repositories;

/// <summary>
/// Implements the foundational Repository layer in the JsonApiDotNetCore architecture that uses Entity Framework Core.
/// </summary>
/// <typeparam name="TResource">
/// The resource type.
/// </typeparam>
/// <typeparam name="TId">
/// The resource identifier type.
/// </typeparam>
[PublicAPI]
public class EntityFrameworkCoreRepository<TResource, TId> : IResourceRepository<TResource, TId>, IRepositorySupportsTransaction
    where TResource : class, IIdentifiable<TId>
{
    private readonly IJsonApiRequest _request;
    private readonly ITargetedFields _targetedFields;
    private readonly DbContext _dbContext;
    private readonly IDbContextResolver _dbContextResolver;
    private readonly IResourceGraph _resourceGraph;
    private readonly IResourceFactory _resourceFactory;
    private readonly IQueryConstraintProvider[] _constraintProviders;
    private readonly IResourceDefinitionAccessor _resourceDefinitionAccessor;
    private readonly IQueryableBuilder _queryableBuilder;
    private readonly TraceLogWriter<EntityFrameworkCoreRepository<TResource, TId>> _traceWriter;

    /// <inheritdoc />
    public virtual string? TransactionId => _dbContext.Database.CurrentTransaction?.TransactionId.ToString();

    public EntityFrameworkCoreRepository(IJsonApiRequest request, ITargetedFields targetedFields, IDbContextResolver dbContextResolver,
        IResourceGraph resourceGraph, IResourceFactory resourceFactory, IEnumerable<IQueryConstraintProvider> constraintProviders, ILoggerFactory loggerFactory,
        IResourceDefinitionAccessor resourceDefinitionAccessor, IQueryableBuilder queryableBuilder)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(targetedFields);
        ArgumentNullException.ThrowIfNull(dbContextResolver);
        ArgumentNullException.ThrowIfNull(resourceGraph);
        ArgumentNullException.ThrowIfNull(resourceFactory);
        ArgumentNullException.ThrowIfNull(constraintProviders);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        ArgumentNullException.ThrowIfNull(resourceDefinitionAccessor);
        ArgumentNullException.ThrowIfNull(queryableBuilder);

        _request = request;
        _targetedFields = targetedFields;
        _dbContextResolver = dbContextResolver;
        _dbContext = dbContextResolver.GetContext();
        _resourceGraph = resourceGraph;
        _resourceFactory = resourceFactory;
        _constraintProviders = constraintProviders as IQueryConstraintProvider[] ?? constraintProviders.ToArray();
        _resourceDefinitionAccessor = resourceDefinitionAccessor;
        _queryableBuilder = queryableBuilder;
        _traceWriter = new TraceLogWriter<EntityFrameworkCoreRepository<TResource, TId>>(loggerFactory);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyCollection<TResource>> GetAsync(QueryLayer queryLayer, CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            queryLayer
        });

        ArgumentNullException.ThrowIfNull(queryLayer);

        using (CodeTimingSessionManager.Current.Measure("Repository - Get resource(s)"))
        {
            IQueryable<TResource> query = ApplyQueryLayer(queryLayer);

            using (CodeTimingSessionManager.Current.Measure("Execute SQL (data)", MeasurementSettings.ExcludeDatabaseInPercentages))
            {
                List<TResource> resources = await query.ToListAsync(cancellationToken);
                return resources.AsReadOnly();
            }
        }
    }

    /// <inheritdoc />
    public virtual async Task<int> CountAsync(FilterExpression? filter, CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            filter
        });

        using (CodeTimingSessionManager.Current.Measure("Repository - Count resources"))
        {
            ResourceType resourceType = _resourceGraph.GetResourceType<TResource>();

            var layer = new QueryLayer(resourceType)
            {
                Filter = filter
            };

            IQueryable<TResource> query = ApplyQueryLayer(layer);

            using (CodeTimingSessionManager.Current.Measure("Execute SQL (count)", MeasurementSettings.ExcludeDatabaseInPercentages))
            {
                return await query.CountAsync(cancellationToken);
            }
        }
    }

    protected virtual IQueryable<TResource> ApplyQueryLayer(QueryLayer queryLayer)
    {
        ArgumentNullException.ThrowIfNull(queryLayer);

        _traceWriter.LogMethodStart(new
        {
            queryLayer
        });

        ArgumentNullException.ThrowIfNull(queryLayer);

        _traceWriter.LogDebug(queryLayer);

        using (CodeTimingSessionManager.Current.Measure("Convert QueryLayer to System.Expression"))
        {
            IQueryable<TResource> source = GetAll();

            // @formatter:wrap_chained_method_calls chop_always
            // @formatter:wrap_before_first_method_call true

            QueryableHandlerExpression[] queryableHandlers = _constraintProviders
                .SelectMany(provider => provider.GetConstraints())
                .OfType<ExpressionInRelationshipChainScope>()
                .Where(expressionInScope => expressionInScope.Scope == null)
                .Select(expressionInScope => expressionInScope.Expression)
                .OfType<QueryableHandlerExpression>()
                .ToArray();

            // @formatter:wrap_before_first_method_call restore
            // @formatter:wrap_chained_method_calls restore

            foreach (QueryableHandlerExpression queryableHandler in queryableHandlers)
            {
                source = queryableHandler.Apply(source);
            }

            var context = QueryableBuilderContext.CreateRoot(source, typeof(Queryable), _dbContext.Model, null);
            Expression expression = _queryableBuilder.ApplyQuery(queryLayer, context);

            _traceWriter.LogDebug(expression);

            using (CodeTimingSessionManager.Current.Measure("Convert System.Expression to IQueryable"))
            {
                return source.Provider.CreateQuery<TResource>(expression);
            }
        }
    }

    protected virtual IQueryable<TResource> GetAll()
    {
        IQueryable<TResource> source = _dbContext.Set<TResource>();

        int? majorVersion = typeof(DbContext).Assembly.GetName().Version?.Major;

        if (majorVersion == 11)
        {
            // Workaround for EF Core 11 bug at https://github.com/dotnet/efcore/issues/39670.
            // Try removing this after the first EF Core 11 patch release and see what breaks.
            return source;
        }

        return GetTrackingBehavior() switch
        {
            QueryTrackingBehavior.NoTrackingWithIdentityResolution => source.AsNoTrackingWithIdentityResolution(),
            QueryTrackingBehavior.NoTracking => source.AsNoTracking(),
            QueryTrackingBehavior.TrackAll => source.AsTracking(),
            _ => source
        };
    }

    protected virtual QueryTrackingBehavior? GetTrackingBehavior()
    {
        // EF Core rejects the way we project sparse fieldsets when owned entities are involved, unless the query is explicitly
        // marked as non-tracked (see https://github.com/dotnet/EntityFramework.Docs/issues/2205#issuecomment-1542914439).
        return _request.IsReadOnly ? QueryTrackingBehavior.NoTrackingWithIdentityResolution : null;
    }

    /// <inheritdoc />
    public virtual Task<TResource> GetForCreateAsync(Type resourceClrType, TId id, CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            resourceClrType,
            id
        });

        ArgumentNullException.ThrowIfNull(resourceClrType);

        var resource = (TResource)_resourceFactory.CreateInstance(resourceClrType);
        resource.Id = id;

        return Task.FromResult(resource);
    }

    /// <inheritdoc />
    public virtual async Task CreateAsync(TResource resourceFromRequest, TResource resourceForDatabase, CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            resourceFromRequest,
            resourceForDatabase
        });

        ArgumentNullException.ThrowIfNull(resourceFromRequest);
        ArgumentNullException.ThrowIfNull(resourceForDatabase);

        using IDisposable _ = CodeTimingSessionManager.Current.Measure("Repository - Create resource");

        foreach (RelationshipAttribute relationship in _targetedFields.Relationships)
        {
            object? rightValue = relationship.GetValue(resourceFromRequest);

            object? rightValueEvaluated = await VisitSetRelationshipAsync(resourceForDatabase, relationship, rightValue, WriteOperationKind.CreateResource,
                cancellationToken);

            await UpdateRelationshipAsync(relationship, resourceForDatabase, rightValueEvaluated, cancellationToken);
        }

        foreach (AttrAttribute attribute in _targetedFields.Attributes)
        {
            attribute.SetValue(resourceForDatabase, attribute.GetValue(resourceFromRequest));
        }

        await _resourceDefinitionAccessor.OnWritingAsync(resourceForDatabase, WriteOperationKind.CreateResource, cancellationToken);

        DbSet<TResource> dbSet = _dbContext.Set<TResource>();
        await dbSet.AddAsync(resourceForDatabase, cancellationToken);

        await SaveChangesAsync(cancellationToken);

        await _resourceDefinitionAccessor.OnWriteSucceededAsync(resourceForDatabase, WriteOperationKind.CreateResource, cancellationToken);

        _dbContext.ResetChangeTracker();
    }

    private async Task<object?> VisitSetRelationshipAsync(TResource leftResource, RelationshipAttribute relationship, object? rightValue,
        WriteOperationKind writeOperation, CancellationToken cancellationToken)
    {
        if (relationship is HasOneAttribute hasOneRelationship)
        {
            return await _resourceDefinitionAccessor.OnSetToOneRelationshipAsync(leftResource, hasOneRelationship, (IIdentifiable?)rightValue, writeOperation,
                cancellationToken);
        }

        if (relationship is HasManyAttribute hasManyRelationship)
        {
            HashSet<IIdentifiable> rightResourceIds = CollectionConverter.Instance.ExtractResources(rightValue).ToHashSet(IdentifiableComparer.Instance);

            await _resourceDefinitionAccessor.OnSetToManyRelationshipAsync(leftResource, hasManyRelationship, rightResourceIds, writeOperation,
                cancellationToken);

            return rightResourceIds;
        }

        return rightValue;
    }

    private async Task AssignRelationshipAsync(TResource leftResource, RelationshipAttribute relationship, object? rightValue,
        WriteOperationKind writeOperation, CancellationToken cancellationToken)
    {
        object? rightValueEvaluated = await VisitSetRelationshipAsync(leftResource, relationship, rightValue, writeOperation, cancellationToken);

        AssertIsNotClearingRequiredToOneRelationship(relationship, rightValueEvaluated);

        await UpdateRelationshipAsync(relationship, leftResource, rightValueEvaluated, cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task<TResource?> GetForUpdateAsync(QueryLayer queryLayer, CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            queryLayer
        });

        ArgumentNullException.ThrowIfNull(queryLayer);

        using IDisposable _ = CodeTimingSessionManager.Current.Measure("Repository - Get resource for update");

        IReadOnlyCollection<TResource> resources = await GetAsync(queryLayer, cancellationToken);
        return resources.FirstOrDefault();
    }

    /// <inheritdoc />
    public virtual async Task UpdateAsync(TResource resourceFromRequest, TResource resourceFromDatabase, CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            resourceFromRequest,
            resourceFromDatabase
        });

        ArgumentNullException.ThrowIfNull(resourceFromRequest);
        ArgumentNullException.ThrowIfNull(resourceFromDatabase);

        using IDisposable _ = CodeTimingSessionManager.Current.Measure("Repository - Update resource");

        foreach (RelationshipAttribute relationship in _targetedFields.Relationships)
        {
            object? rightValue = relationship.GetValue(resourceFromRequest);
            await AssignRelationshipAsync(resourceFromDatabase, relationship, rightValue, WriteOperationKind.UpdateResource, cancellationToken);
        }

        foreach (AttrAttribute attribute in _targetedFields.Attributes)
        {
            attribute.SetValue(resourceFromDatabase, attribute.GetValue(resourceFromRequest));
        }

        await _resourceDefinitionAccessor.OnWritingAsync(resourceFromDatabase, WriteOperationKind.UpdateResource, cancellationToken);

        await SaveChangesAsync(cancellationToken);

        await _resourceDefinitionAccessor.OnWriteSucceededAsync(resourceFromDatabase, WriteOperationKind.UpdateResource, cancellationToken);

        _dbContext.ResetChangeTracker();
    }

    protected void AssertIsNotClearingRequiredToOneRelationship(RelationshipAttribute relationship, object? rightValue)
    {
        ArgumentNullException.ThrowIfNull(relationship);

        if (relationship is HasOneAttribute)
        {
            INavigation? navigation = GetNavigation(relationship);
            bool isRelationshipRequired = navigation?.ForeignKey.IsRequired ?? false;

            bool isClearingRelationship = rightValue == null;

            if (isRelationshipRequired && isClearingRelationship)
            {
                string resourceName = _resourceGraph.GetResourceType<TResource>().PublicName;
                throw new CannotClearRequiredRelationshipException(relationship.PublicName, resourceName);
            }
        }
    }

    /// <inheritdoc />
    public virtual async Task DeleteAsync(TResource? resourceFromDatabase, [DisallowNull] TId id, CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            resourceFromDatabase,
            id
        });

        ArgumentNullException.ThrowIfNull(id);

        using IDisposable _ = CodeTimingSessionManager.Current.Measure("Repository - Delete resource");

        // This enables OnWritingAsync() to fetch the resource, which adds it to the change tracker.
        // If so, we'll reuse the tracked resource instead of this placeholder resource.
        TResource placeholderResource = resourceFromDatabase ?? _resourceFactory.CreateInstance<TResource>();
        placeholderResource.Id = id;

        await _resourceDefinitionAccessor.OnWritingAsync(placeholderResource, WriteOperationKind.DeleteResource, cancellationToken);

        var resourceTracked = (TResource)_dbContext.GetTrackedOrAttach(placeholderResource);

        // See https://github.com/json-api-dotnet/JsonApiDotNetCore/issues/1118.
        await LoadReferencingEntitiesAsync(resourceTracked, cancellationToken);

        _dbContext.Remove(resourceTracked);

        await SaveChangesAsync(cancellationToken);

        await _resourceDefinitionAccessor.OnWriteSucceededAsync(resourceTracked, WriteOperationKind.DeleteResource, cancellationToken);
    }

    private async Task LoadReferencingEntitiesAsync(TResource resourceTracked, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resourceTracked);

        Type entityClrType = resourceTracked.GetType();
        IReadOnlyList<IReadOnlyForeignKey> foreignKeys = _dbContextResolver.GetForeignKeysRequiringClientSetNullOnDelete(entityClrType);

        if (foreignKeys.Count > 0)
        {
            EntityEntry<TResource> entityEntry = _dbContext.Entry(resourceTracked);

            foreach (IGrouping<IReadOnlyEntityType, IReadOnlyForeignKey> foreignKeyGroup in foreignKeys.GroupBy(foreignKey => foreignKey.DeclaringEntityType))
            {
                cancellationToken.ThrowIfCancellationRequested();

                await LoadDependentEntitiesAsync(entityEntry, foreignKeyGroup.Key, foreignKeyGroup, cancellationToken);
            }
        }
    }

    private async Task LoadDependentEntitiesAsync(EntityEntry principalEntry, IReadOnlyEntityType declaringEntityType,
        IEnumerable<IReadOnlyForeignKey> foreignKeys, CancellationToken cancellationToken)
    {
        Type dependentClrType = declaringEntityType.ClrType;
        ParameterExpression parameter = Expression.Parameter(dependentClrType, "entity");
        Expression? combinedComparison = null;

        foreach (IReadOnlyForeignKey foreignKey in foreignKeys)
        {
            Expression? foreignKeyComparison = null;

            for (int index = 0; index < foreignKey.Properties.Count; index++)
            {
                IReadOnlyProperty dependentProperty = foreignKey.Properties[index];
                IReadOnlyProperty principalProperty = foreignKey.PrincipalKey.Properties[index];

                object? principalValue = principalEntry.Property(principalProperty.Name).CurrentValue;

                Expression propertyAccess = Expression.Call(typeof(EF), nameof(EF.Property), [dependentProperty.ClrType], parameter,
                    Expression.Constant(dependentProperty.Name));

                Expression principalParameter = principalValue != null
                    ? SystemExpressionBuilder.CloseOver(principalValue)
                    : Expression.Default(principalProperty.ClrType);

                Expression valueAccess = Expression.Convert(principalParameter, dependentProperty.ClrType);

                Expression comparison = Expression.Equal(propertyAccess, valueAccess);
                foreignKeyComparison = foreignKeyComparison == null ? comparison : Expression.AndAlso(foreignKeyComparison, comparison);
            }

            if (foreignKeyComparison != null)
            {
                combinedComparison = combinedComparison == null ? foreignKeyComparison : Expression.OrElse(combinedComparison, foreignKeyComparison);
            }
        }

        if (combinedComparison != null)
        {
            LambdaExpression predicate = Expression.Lambda(combinedComparison, parameter);
            IQueryable query = _dbContext.Set(dependentClrType).Where(predicate);
            await query.LoadAsync(cancellationToken);
        }
    }

    private INavigation? GetNavigation(RelationshipAttribute relationship)
    {
        IEntityType? entityType = _dbContext.Model.FindEntityType(relationship.LeftType.ClrType);
        return entityType?.FindNavigation(relationship.Property.Name);
    }

    /// <inheritdoc />
    public virtual async Task SetRelationshipAsync(TResource leftResource, object? rightValue, CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            leftResource,
            rightValue
        });

        ArgumentNullException.ThrowIfNull(leftResource);

        using IDisposable _ = CodeTimingSessionManager.Current.Measure("Repository - Set relationship");

        RelationshipAttribute relationship = _targetedFields.Relationships.Single();

        await AssignRelationshipAsync(leftResource, relationship, rightValue, WriteOperationKind.SetRelationship, cancellationToken);

        await _resourceDefinitionAccessor.OnWritingAsync(leftResource, WriteOperationKind.SetRelationship, cancellationToken);

        await SaveChangesAsync(cancellationToken);

        await _resourceDefinitionAccessor.OnWriteSucceededAsync(leftResource, WriteOperationKind.SetRelationship, cancellationToken);
    }

    /// <inheritdoc />
    public virtual async Task AddToToManyRelationshipAsync(TResource? leftResource, [DisallowNull] TId leftId, ISet<IIdentifiable> rightResourceIds,
        CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            leftResource,
            leftId,
            rightResourceIds
        });

        ArgumentNullException.ThrowIfNull(leftId);
        ArgumentNullException.ThrowIfNull(rightResourceIds);

        using IDisposable _ = CodeTimingSessionManager.Current.Measure("Repository - Add to to-many relationship");

        var relationship = (HasManyAttribute)_targetedFields.Relationships.Single();

        // This enables OnAddToRelationshipAsync() or OnWritingAsync() to fetch the resource, which adds it to the change tracker.
        // If so, we'll reuse the tracked resource instead of this placeholder resource.
        TResource leftPlaceholderResource = leftResource ?? _resourceFactory.CreateInstance<TResource>();
        leftPlaceholderResource.Id = leftId;

        await _resourceDefinitionAccessor.OnAddToRelationshipAsync(leftPlaceholderResource, relationship, rightResourceIds, cancellationToken);

        if (rightResourceIds.Count > 0)
        {
            var leftResourceTracked = (TResource)_dbContext.GetTrackedOrAttach(leftPlaceholderResource);
            ISet<IIdentifiable> rightValueToStore = GetRightValueToStoreForAddToToMany(leftResourceTracked, relationship, rightResourceIds);

            await UpdateRelationshipAsync(relationship, leftResourceTracked, rightValueToStore, cancellationToken);

            await _resourceDefinitionAccessor.OnWritingAsync(leftResourceTracked, WriteOperationKind.AddToRelationship, cancellationToken);
            leftResourceTracked = (TResource)_dbContext.GetTrackedOrAttach(leftResourceTracked);

            await SaveChangesAsync(cancellationToken);

            await _resourceDefinitionAccessor.OnWriteSucceededAsync(leftResourceTracked, WriteOperationKind.AddToRelationship, cancellationToken);
        }
    }

    private ISet<IIdentifiable> GetRightValueToStoreForAddToToMany(TResource leftResource, HasManyAttribute relationship,
        ISet<IIdentifiable> rightResourceIdsToAdd)
    {
        object? rightValueStored = relationship.GetValue(leftResource);

        // @formatter:wrap_chained_method_calls chop_always
        // @formatter:wrap_after_property_in_chained_method_calls true

        HashSet<IIdentifiable> rightResourceIdsStored = CollectionConverter.Instance
            .ExtractResources(rightValueStored)
            .Select(_dbContext.GetTrackedOrAttach)
            .ToHashSet(IdentifiableComparer.Instance);

        // @formatter:wrap_after_property_in_chained_method_calls restore
        // @formatter:wrap_chained_method_calls restore

        if (rightResourceIdsStored.Count > 0)
        {
            rightResourceIdsStored.UnionWith(rightResourceIdsToAdd);
            return rightResourceIdsStored;
        }

        return rightResourceIdsToAdd;
    }

    /// <inheritdoc />
    public virtual async Task RemoveFromToManyRelationshipAsync(TResource leftResource, ISet<IIdentifiable> rightResourceIds,
        CancellationToken cancellationToken)
    {
        _traceWriter.LogMethodStart(new
        {
            leftResource,
            rightResourceIds
        });

        ArgumentNullException.ThrowIfNull(leftResource);
        ArgumentNullException.ThrowIfNull(rightResourceIds);

        using IDisposable _ = CodeTimingSessionManager.Current.Measure("Repository - Remove from to-many relationship");

        var relationship = (HasManyAttribute)_targetedFields.Relationships.Single();
        HashSet<IIdentifiable> rightResourceIdsToRemove = rightResourceIds.ToHashSet(IdentifiableComparer.Instance);

        await _resourceDefinitionAccessor.OnRemoveFromRelationshipAsync(leftResource, relationship, rightResourceIdsToRemove, cancellationToken);

        if (rightResourceIdsToRemove.Count > 0)
        {
            var leftResourceTracked = (TResource)_dbContext.GetTrackedOrAttach(leftResource);

            // Make Entity Framework Core believe any additional resources added from ResourceDefinition already exist in database.
            IIdentifiable[] extraResourceIdsToRemove = rightResourceIdsToRemove.Where(rightId => !rightResourceIds.Contains(rightId)).ToArray();

            object? rightValueStored = relationship.GetValue(leftResourceTracked);

            // @formatter:wrap_chained_method_calls chop_always
            // @formatter:wrap_after_property_in_chained_method_calls true

            IIdentifiable[] rightResourceIdsStored = CollectionConverter.Instance
                .ExtractResources(rightValueStored)
                .Concat(extraResourceIdsToRemove)
                .Select(_dbContext.GetTrackedOrAttach)
                .ToArray();

            // @formatter:wrap_after_property_in_chained_method_calls restore
            // @formatter:wrap_chained_method_calls restore

            rightValueStored = CollectionConverter.Instance.CopyToTypedCollection(rightResourceIdsStored, relationship.Property.PropertyType);
            relationship.SetValue(leftResourceTracked, rightValueStored);

            MarkRelationshipAsLoaded(leftResourceTracked, relationship);

            HashSet<IIdentifiable> rightResourceIdsToStore = rightResourceIdsStored.ToHashSet(IdentifiableComparer.Instance);
            rightResourceIdsToStore.ExceptWith(rightResourceIdsToRemove);

            if (!rightResourceIdsToStore.SetEquals(rightResourceIdsStored))
            {
                await UpdateRelationshipAsync(relationship, leftResourceTracked, rightResourceIdsToStore, cancellationToken);

                await _resourceDefinitionAccessor.OnWritingAsync(leftResourceTracked, WriteOperationKind.RemoveFromRelationship, cancellationToken);

                await SaveChangesAsync(cancellationToken);

                await _resourceDefinitionAccessor.OnWriteSucceededAsync(leftResourceTracked, WriteOperationKind.RemoveFromRelationship, cancellationToken);
            }
        }
    }

    private void MarkRelationshipAsLoaded(TResource leftResource, RelationshipAttribute relationship)
    {
        EntityEntry<TResource> leftEntry = _dbContext.Entry(leftResource);
        CollectionEntry rightCollectionEntry = leftEntry.Collection(relationship.Property.Name);
        rightCollectionEntry.IsLoaded = true;

        if (rightCollectionEntry.Metadata is ISkipNavigation skipNavigation)
        {
            MarkManyToManyRelationshipAsLoaded(leftEntry, skipNavigation);
        }
    }

    private void MarkManyToManyRelationshipAsLoaded(EntityEntry<TResource> leftEntry, ISkipNavigation skipNavigation)
    {
        string[] primaryKeyNames = skipNavigation.ForeignKey.PrincipalKey.Properties.Select(property => property.Name).ToArray();
        object?[] primaryKeyValues = GetCurrentKeyValues(leftEntry, primaryKeyNames);

        string[] foreignKeyNames = skipNavigation.ForeignKey.Properties.Select(property => property.Name).ToArray();

        foreach (EntityEntry joinEntry in _dbContext.ChangeTracker.Entries().Where(entry => entry.Metadata == skipNavigation.JoinEntityType).ToArray())
        {
            object?[] foreignKeyValues = GetCurrentKeyValues(joinEntry, foreignKeyNames);

            if (primaryKeyValues.SequenceEqual(foreignKeyValues))
            {
                joinEntry.State = EntityState.Unchanged;
            }
        }
    }

    private static object?[] GetCurrentKeyValues(EntityEntry entry, IEnumerable<string> keyNames)
    {
        return keyNames.Select(keyName => entry.Property(keyName).CurrentValue).ToArray();
    }

    protected async Task UpdateRelationshipAsync(RelationshipAttribute relationship, TResource leftResource, object? valueToAssign,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        ArgumentNullException.ThrowIfNull(leftResource);

        object? trackedValueToAssign = EnsureRelationshipValueToAssignIsTracked(valueToAssign, relationship.Property.PropertyType);

        await LoadConflictingOneToOneDependentAsync(relationship, trackedValueToAssign, cancellationToken);

        relationship.SetValue(leftResource, trackedValueToAssign);
    }

    private async Task LoadConflictingOneToOneDependentAsync(RelationshipAttribute relationship, object? trackedValueToAssign,
        CancellationToken cancellationToken)
    {
        // See https://github.com/json-api-dotnet/JsonApiDotNetCore/issues/502.
        if (trackedValueToAssign != null && relationship is HasOneAttribute)
        {
            INavigation? navigation = GetNavigation(relationship);

            if (navigation is { IsOnDependent: true, ForeignKey.IsUnique: true })
            {
                EntityEntry principalEntry = _dbContext.Entry(trackedValueToAssign);

                if (navigation.Inverse != null)
                {
                    ReferenceEntry referenceEntry = principalEntry.Reference(navigation.Inverse.Name);

                    if (!referenceEntry.IsLoaded)
                    {
                        await referenceEntry.LoadAsync(cancellationToken);
                    }
                }
                else
                {
                    await LoadDependentEntitiesAsync(principalEntry, navigation.ForeignKey.DeclaringEntityType, [navigation.ForeignKey], cancellationToken);
                }
            }
        }
    }

    private object? EnsureRelationshipValueToAssignIsTracked(object? rightValue, Type relationshipPropertyType)
    {
        if (rightValue == null)
        {
            return null;
        }

        IReadOnlyCollection<IIdentifiable> rightResources = CollectionConverter.Instance.ExtractResources(rightValue);
        IIdentifiable[] rightResourcesTracked = rightResources.Select(_dbContext.GetTrackedOrAttach).ToArray();

        return rightValue is IEnumerable
            ? CollectionConverter.Instance.CopyToTypedCollection(rightResourcesTracked, relationshipPropertyType)
            : rightResourcesTracked.Single();
    }

    protected virtual async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using IDisposable _ = CodeTimingSessionManager.Current.Measure("Persist EF Core changes", MeasurementSettings.ExcludeDatabaseInPercentages);

            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (IsTransient(exception))
        {
            // Let transient DbUpdateException bubble up unwrapped so EF Core's execution strategy can retry.
            throw;
        }
        catch (Exception exception) when (exception is DbUpdateException or InvalidOperationException)
        {
            _dbContext.ResetChangeTracker();

            throw new DataStoreUpdateException(exception);
        }
    }

    private static bool IsTransient(Exception? exception)
    {
        while (exception != null)
        {
            if (exception is TimeoutException or DbException { IsTransient: true })
            {
                return true;
            }

            exception = exception.InnerException;
        }

        return false;
    }
}
