using System.Linq.Expressions;
using System.Reflection;
using JetBrains.Annotations;
using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Resources;
using JsonApiDotNetCore.Resources.Annotations;
using Microsoft.EntityFrameworkCore.Metadata;

namespace JsonApiDotNetCore.Queries.QueryableBuilding;

/// <inheritdoc cref="ISelectClauseBuilder" />
[PublicAPI]
public class SelectClauseBuilder : QueryClauseBuilder, ISelectClauseBuilder
{
    private static readonly MethodInfo TypeGetTypeMethod = typeof(object).GetMethod("GetType")!;
    private static readonly MethodInfo TypeOpEqualityMethod = typeof(Type).GetMethod("op_Equality")!;
    private static readonly ConstantExpression NullConstant = Expression.Constant(null);

    private readonly IJsonApiOptions _options;
    private readonly IResourceFactory _resourceFactory;

    public SelectClauseBuilder(IJsonApiOptions options, IResourceFactory resourceFactory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(resourceFactory);

        _options = options;
        _resourceFactory = resourceFactory;
    }

    public virtual Expression ApplySelect(FieldSelection selection, QueryClauseBuilderContext context)
    {
        ArgumentNullException.ThrowIfNull(selection);

        Expression bodyInitializer = CreateLambdaBodyInitializer(selection, context.ResourceType!, false, context);

        LambdaExpression lambda = Expression.Lambda(bodyInitializer, context.LambdaScope.Parameter);

        return SelectExtensionMethodCall(context.ExtensionType, context.Source, context.LambdaScope.Parameter.Type, lambda);
    }

    private Expression CreateLambdaBodyInitializer(FieldSelection selection, ResourceType resourceType, bool lambdaAccessorRequiresTestForNull,
        QueryClauseBuilderContext context)
    {
        AssertSameType(context.LambdaScope.Accessor.Type, resourceType);

        IReadOnlyEntityType entityType = context.EntityModel.FindEntityType(resourceType.ClrType)!;
        IReadOnlyEntityType[] concreteEntityTypes = entityType.GetConcreteDerivedTypesInclusive().ToArray();

        Expression bodyInitializer = concreteEntityTypes.Length > 1
            ? CreateLambdaBodyInitializerForTypeHierarchy(selection, resourceType, concreteEntityTypes, context)
            : CreateLambdaBodyInitializerForSingleType(selection, resourceType, context);

        if (!lambdaAccessorRequiresTestForNull)
        {
            return bodyInitializer;
        }

        return TestForNull(context.LambdaScope.Accessor, bodyInitializer);
    }

    private static void AssertSameType(Type lambdaAccessorType, ResourceType resourceType)
    {
        ConsistencyGuard.ThrowIf(lambdaAccessorType != resourceType.ClrType,
            $"Mismatch between lambda accessor type '{lambdaAccessorType.Name}' and resource type '{resourceType.ClrType.Name}'.");
    }

    private Expression CreateLambdaBodyInitializerForTypeHierarchy(FieldSelection selection, ResourceType baseResourceType,
        IEnumerable<IReadOnlyEntityType> concreteEntityTypes, QueryClauseBuilderContext context)
    {
        IReadOnlySet<ResourceType> resourceTypes = selection.GetResourceTypes();
        Expression rootCondition = context.LambdaScope.Accessor;

        foreach (IReadOnlyEntityType entityType in concreteEntityTypes)
        {
            ResourceType? resourceType = resourceTypes.SingleOrDefault(type => type.ClrType == entityType.ClrType);

            if (resourceType != null)
            {
                FieldSelectors fieldSelectors = selection.GetOrCreateSelectors(resourceType);

                if (!fieldSelectors.IsEmpty)
                {
                    Dictionary<PropertyInfo, PropertySelector>.ValueCollection propertySelectors =
                        ToPropertySelectors(fieldSelectors, resourceType, entityType.ClrType, context.EntityModel);

                    MemberBinding[] propertyAssignments = propertySelectors.Select(selector => CreatePropertyAssignment(selector, context))
                        .Cast<MemberBinding>().ToArray();

                    NewExpression createInstance = _resourceFactory.CreateNewExpression(entityType.ClrType);
                    MemberInitExpression memberInit = Expression.MemberInit(createInstance, propertyAssignments);
                    UnaryExpression castToBaseType = Expression.Convert(memberInit, baseResourceType.ClrType);

                    BinaryExpression typeCheck = CreateRuntimeTypeCheck(context.LambdaScope, entityType.ClrType);
                    rootCondition = Expression.Condition(typeCheck, castToBaseType, rootCondition);
                }
            }
        }

        return rootCondition;
    }

    private static BinaryExpression CreateRuntimeTypeCheck(LambdaScope lambdaScope, Type concreteClrType)
    {
        // Emitting "resource.GetType() == typeof(Article)" instead of "resource is Article" so we don't need to check for most-derived
        // types first. This way, we can fall back to "anything else" at the end without worrying about order.

        Expression concreteTypeConstant = SystemExpressionBuilder.CloseOver(concreteClrType);
        MethodCallExpression getTypeCall = Expression.Call(lambdaScope.Accessor, TypeGetTypeMethod);

        return Expression.MakeBinary(ExpressionType.Equal, getTypeCall, concreteTypeConstant, false, TypeOpEqualityMethod);
    }

    private MemberInitExpression CreateLambdaBodyInitializerForSingleType(FieldSelection selection, ResourceType resourceType,
        QueryClauseBuilderContext context)
    {
        FieldSelectors fieldSelectors = selection.GetOrCreateSelectors(resourceType);

        Dictionary<PropertyInfo, PropertySelector>.ValueCollection propertySelectors =
            ToPropertySelectors(fieldSelectors, resourceType, context.LambdaScope.Accessor.Type, context.EntityModel);

        MemberBinding[] propertyAssignments = propertySelectors.Select(selector => CreatePropertyAssignment(selector, context)).Cast<MemberBinding>().ToArray();
        NewExpression createInstance = _resourceFactory.CreateNewExpression(context.LambdaScope.Accessor.Type);
        return Expression.MemberInit(createInstance, propertyAssignments);
    }

    private static Dictionary<PropertyInfo, PropertySelector>.ValueCollection ToPropertySelectors(FieldSelectors fieldSelectors, ResourceType resourceType,
        Type elementType, IReadOnlyModel entityModel)
    {
        var propertySelectors = new Dictionary<PropertyInfo, PropertySelector>();

        if (fieldSelectors.IsEmpty || fieldSelectors.ContainsReadOnlyAttribute || fieldSelectors.ContainsOnlyRelationships)
        {
            // If a read-only attribute is selected, its calculated value likely depends on another property, so fetch all scalar properties.
            // And only selecting relationships implicitly means to fetch all scalar properties as well.
            // Additionally, empty selectors (originating from eliminated includes) indicate to fetch all scalar properties too.

            IncludeAllScalarProperties(elementType, propertySelectors, entityModel);
        }

        IncludeFields(fieldSelectors, propertySelectors);
        IncludeEagerLoads(resourceType, propertySelectors);

        return propertySelectors.Values;
    }

    private static void IncludeAllScalarProperties(Type elementType, Dictionary<PropertyInfo, PropertySelector> propertySelectors, IReadOnlyModel entityModel)
    {
        IReadOnlyEntityType entityType = entityModel.GetEntityTypes().Single(type => type.ClrType == elementType);

        foreach (IReadOnlyProperty property in entityType.GetProperties().Where(property => !property.IsShadowProperty()))
        {
            var propertySelector = new PropertySelector(property.PropertyInfo!);
            IncludeWritableProperty(propertySelector, propertySelectors);
        }

        foreach (IReadOnlyComplexProperty complexProperty in entityType.GetComplexProperties())
        {
            var propertySelector = new PropertySelector(complexProperty.PropertyInfo!);
            IncludeWritableProperty(propertySelector, propertySelectors);
        }

        foreach (IReadOnlyNavigation navigation in entityType.GetNavigations()
            .Where(navigation => navigation.ForeignKey.IsOwnership && !navigation.IsShadowProperty()))
        {
            var propertySelector = new PropertySelector(navigation.PropertyInfo!);
            IncludeWritableProperty(propertySelector, propertySelectors);
        }
    }

    private static void IncludeFields(FieldSelectors fieldSelectors, Dictionary<PropertyInfo, PropertySelector> propertySelectors)
    {
        foreach ((ResourceFieldAttribute resourceField, QueryLayer? nextLayer) in fieldSelectors)
        {
            FieldSelectors? childSelectors = resourceField is AttrAttribute attr ? fieldSelectors.GetChildSelectors(attr) : null;
            var propertySelector = new PropertySelector(resourceField.Property, nextLayer, childSelectors);
            IncludeWritableProperty(propertySelector, propertySelectors);
        }
    }

    private static void IncludeWritableProperty(PropertySelector propertySelector, Dictionary<PropertyInfo, PropertySelector> propertySelectors)
    {
        if (propertySelector.Property.SetMethod != null)
        {
            propertySelectors[propertySelector.Property] = propertySelector;
        }
    }

    private static void IncludeEagerLoads(ResourceType resourceType, Dictionary<PropertyInfo, PropertySelector> propertySelectors)
    {
        foreach (EagerLoadAttribute eagerLoad in resourceType.EagerLoads)
        {
            var propertySelector = new PropertySelector(eagerLoad.Property);

            // When an entity navigation property is decorated with both EagerLoadAttribute and RelationshipAttribute,
            // it may already exist with a sub-layer. So do not overwrite in that case.
            propertySelectors.TryAdd(propertySelector.Property, propertySelector);
        }
    }

    private MemberAssignment CreatePropertyAssignment(PropertySelector propertySelector, QueryClauseBuilderContext context)
    {
        bool requiresUpCast = context.LambdaScope.Accessor.Type != propertySelector.Property.DeclaringType &&
            context.LambdaScope.Accessor.Type.IsAssignableFrom(propertySelector.Property.DeclaringType);

        UnaryExpression? derivedAccessor = requiresUpCast ? Expression.Convert(context.LambdaScope.Accessor, propertySelector.Property.DeclaringType!) : null;

        MemberExpression propertyAccess = derivedAccessor != null
            ? Expression.MakeMemberAccess(derivedAccessor, propertySelector.Property)
            : Expression.Property(context.LambdaScope.Accessor, propertySelector.Property);

        Expression assignmentRightHandSide = propertyAccess;

        if (propertySelector.NextLayer != null)
        {
            QueryClauseBuilderContext rightHandSideContext =
                derivedAccessor != null ? context.WithLambdaScope(context.LambdaScope.WithAccessor(derivedAccessor)) : context;

            assignmentRightHandSide = CreateAssignmentRightHandSideForLayer(propertySelector.NextLayer, propertyAccess,
                propertySelector.Property, rightHandSideContext);
        }
        else if (_options.ProjectCompoundAttributeMembers && propertySelector.ChildSelectors is { IsEmpty: false })
        {
            if (CollectionConverter.Instance.FindCollectionElementType(propertySelector.Property.PropertyType) == null)
            {
                IReadOnlyEntityType? entityType = context.EntityModel.FindEntityType(propertySelector.Property.DeclaringType!);
                IReadOnlyComplexProperty? compoundProperty = entityType?.FindComplexProperty(propertySelector.Property);

                assignmentRightHandSide = CreateCompoundMemberInit(propertySelector.ChildSelectors, propertyAccess, compoundProperty?.ComplexType, context);
            }
        }

        if (ReferenceEquals(assignmentRightHandSide, propertyAccess))
        {
            IReadOnlyEntityType? declaringEntityType = context.EntityModel.FindEntityType(propertySelector.Property.DeclaringType!);
            IReadOnlyComplexProperty? complexProperty = declaringEntityType?.FindComplexProperty(propertySelector.Property);

            if (complexProperty is { IsCollection: false })
            {
                assignmentRightHandSide = CreateComplexValueCopy(propertyAccess, complexProperty.ComplexType);
            }
            else if (complexProperty is { IsCollection: true })
            {
                assignmentRightHandSide = CreateComplexCollectionCopy(propertyAccess);
            }
        }

        MemberAssignment assignment = Expression.Bind(propertySelector.Property, assignmentRightHandSide);
        return assignment;
    }

    private static Expression CreateComplexCollectionCopy(MemberExpression propertyAccess)
    {
        // Assigning a complex collection directly inside a projection on a related resource makes EF Core 10 fail when identity resolution is used
        // ("Projecting queryable operations on JSON collection is not supported"). Materializing it through ToList/ToArray avoids that.
        Type? elementType = CollectionConverter.Instance.FindCollectionElementType(propertyAccess.Type);

        if (elementType != null)
        {
            if (propertyAccess.Type.IsArray)
            {
                return Expression.Call(typeof(Enumerable), "ToArray", [elementType], propertyAccess);
            }

            if (propertyAccess.Type.IsAssignableFrom(typeof(List<>).MakeGenericType(elementType)))
            {
                return Expression.Call(typeof(Enumerable), "ToList", [elementType], propertyAccess);
            }
        }

        return propertyAccess;
    }

    private Expression CreateComplexValueCopy(MemberExpression propertyAccess, IReadOnlyComplexType complexType)
    {
        // Assigning a complex property as a whole inside a projection makes EF Core 10 fail when identity resolution is used
        // (https://github.com/dotnet/efcore/issues/39322). Copying its members individually avoids that.
        var assignments = new List<MemberBinding>();
        Expression valueAccess = UnwrapNullableValue(propertyAccess);

        foreach (IReadOnlyProperty property in complexType.GetProperties().Where(property => !property.IsShadowProperty()))
        {
            if (property.PropertyInfo is { SetMethod: not null })
            {
                assignments.Add(Expression.Bind(property.PropertyInfo, Expression.Property(valueAccess, property.PropertyInfo)));
            }
        }

        foreach (IReadOnlyComplexProperty nestedProperty in complexType.GetComplexProperties())
        {
            if (nestedProperty.PropertyInfo is { SetMethod: not null })
            {
                MemberExpression nestedAccess = Expression.Property(valueAccess, nestedProperty.PropertyInfo);

                Expression nestedValue = nestedProperty.IsCollection ? nestedAccess : CreateComplexValueCopy(nestedAccess, nestedProperty.ComplexType);
                assignments.Add(Expression.Bind(nestedProperty.PropertyInfo, nestedValue));
            }
        }

        NewExpression createInstance = _resourceFactory.CreateNewExpression(valueAccess.Type);
        MemberInitExpression memberInit = Expression.MemberInit(createInstance, assignments);
        return GuardCompoundInitializer(propertyAccess, memberInit);
    }

    private static Expression UnwrapNullableValue(Expression compoundAccess)
    {
        return Nullable.GetUnderlyingType(compoundAccess.Type) != null ? Expression.Property(compoundAccess, nameof(Nullable<>.Value)) : compoundAccess;
    }

    private static Expression GuardCompoundInitializer(Expression compoundAccess, MemberInitExpression memberInit)
    {
        if (Nullable.GetUnderlyingType(compoundAccess.Type) != null)
        {
            // Nullable structs do not define an equality operator, so test the HasValue property instead.
            MemberExpression hasValue = Expression.Property(compoundAccess, nameof(Nullable<>.HasValue));

            return Expression.Condition(hasValue, Expression.Convert(memberInit, compoundAccess.Type), Expression.Constant(null, compoundAccess.Type));
        }

        if (compoundAccess.Type.IsValueType)
        {
            // A non-nullable struct cannot be null.
            return memberInit;
        }

        return TestForNull(compoundAccess, memberInit);
    }

    private Expression CreateCompoundMemberInit(FieldSelectors childSelectors, MemberExpression propertyAccess, IReadOnlyComplexType? complexType,
        QueryClauseBuilderContext context)
    {
        Expression valueAccess = UnwrapNullableValue(propertyAccess);
        Type compoundClrType = valueAccess.Type;
        var assignments = new List<MemberBinding>();

        if (childSelectors.ContainsReadOnlyAttribute)
        {
            // If a read-only attribute is selected within this compound type, its calculated value likely depends on another property,
            // so fetch all writable properties of this compound type.
            foreach (PropertyInfo property in compoundClrType.GetProperties().Where(p => p.SetMethod != null))
            {
                MemberExpression childPropertyAccess = Expression.Property(valueAccess, property);
                AttrAttribute? childAttr = childSelectors.Keys.OfType<AttrAttribute>().FirstOrDefault(a => a.Property == property);
                FieldSelectors? grandchildSelectors = childAttr != null ? childSelectors.GetChildSelectors(childAttr) : null;

                Expression childRightHandSide = CreateChildRightHandSide(grandchildSelectors, childAttr is { IsCollection: true }, childPropertyAccess,
                    property, complexType, context);

                assignments.Add(Expression.Bind(property, childRightHandSide));
            }
        }
        else
        {
            foreach ((ResourceFieldAttribute resourceField, _) in childSelectors)
            {
                if (resourceField is AttrAttribute childAttr && childAttr.Property.SetMethod != null)
                {
                    MemberExpression childPropertyAccess = Expression.Property(valueAccess, childAttr.Property);
                    FieldSelectors? grandchildSelectors = childSelectors.GetChildSelectors(childAttr);

                    Expression childRightHandSide = CreateChildRightHandSide(grandchildSelectors, childAttr.IsCollection, childPropertyAccess,
                        childAttr.Property, complexType, context);

                    assignments.Add(Expression.Bind(childAttr.Property, childRightHandSide));
                }
            }
        }

        NewExpression createInstance = _resourceFactory.CreateNewExpression(compoundClrType);
        MemberInitExpression memberInit = Expression.MemberInit(createInstance, assignments);
        return GuardCompoundInitializer(propertyAccess, memberInit);
    }

    private Expression CreateChildRightHandSide(FieldSelectors? grandchildSelectors, bool isCollection, MemberExpression childPropertyAccess,
        PropertyInfo childProperty, IReadOnlyComplexType? parentComplexType, QueryClauseBuilderContext context)
    {
        IReadOnlyComplexProperty? childComplexProperty = parentComplexType?.FindComplexProperty(childProperty);

        if (grandchildSelectors is { IsEmpty: false } && !isCollection)
        {
            return CreateCompoundMemberInit(grandchildSelectors, childPropertyAccess, childComplexProperty?.ComplexType, context);
        }

        if (childComplexProperty is { IsCollection: false })
        {
            // A nested compound that is selected as a whole is copied member by member, just like a top-level compound.
            return CreateComplexValueCopy(childPropertyAccess, childComplexProperty.ComplexType);
        }

        return childPropertyAccess;
    }

    private Expression CreateAssignmentRightHandSideForLayer(QueryLayer layer, MemberExpression propertyAccess, PropertyInfo selectorPropertyInfo,
        QueryClauseBuilderContext context)
    {
        Type? collectionElementType = CollectionConverter.Instance.FindCollectionElementType(selectorPropertyInfo.PropertyType);
        Type bodyElementType = collectionElementType ?? selectorPropertyInfo.PropertyType;

        if (collectionElementType != null)
        {
            return CreateCollectionInitializer(selectorPropertyInfo, bodyElementType, layer, context);
        }

        if (layer.Selection == null || layer.Selection.IsEmpty)
        {
            return propertyAccess;
        }

        using LambdaScope initializerScope = context.LambdaScopeFactory.CreateScope(bodyElementType, propertyAccess);
        QueryClauseBuilderContext initializerContext = context.WithLambdaScope(initializerScope);
        return CreateLambdaBodyInitializer(layer.Selection, layer.ResourceType, true, initializerContext);
    }

    private static MethodCallExpression CreateCollectionInitializer(PropertyInfo collectionProperty, Type elementType, QueryLayer layer,
        QueryClauseBuilderContext context)
    {
        MemberExpression propertyExpression = Expression.Property(context.LambdaScope.Accessor, collectionProperty);

        var nestedContext = new QueryableBuilderContext(propertyExpression, elementType, typeof(Enumerable), context.EntityModel, context.LambdaScopeFactory,
            context.State);

        Expression layerExpression = context.QueryableBuilder.ApplyQuery(layer, nestedContext);

        string operationName = CollectionConverter.Instance.TypeCanContainHashSet(collectionProperty.PropertyType) ? "ToHashSet" : "ToList";
        return CopyCollectionExtensionMethodCall(layerExpression, operationName, elementType);
    }

    private static ConditionalExpression TestForNull(Expression expressionToTest, Expression ifFalseExpression)
    {
        BinaryExpression equalsNull = Expression.Equal(expressionToTest, NullConstant);
        return Expression.Condition(equalsNull, Expression.Convert(NullConstant, expressionToTest.Type), ifFalseExpression);
    }

    private static MethodCallExpression CopyCollectionExtensionMethodCall(Expression source, string operationName, Type elementType)
    {
        return Expression.Call(typeof(Enumerable), operationName, [elementType], source);
    }

    private static MethodCallExpression SelectExtensionMethodCall(Type extensionType, Expression source, Type elementType, Expression selectBody)
    {
        Type[] typeArguments =
        [
            elementType,
            elementType
        ];

        return Expression.Call(extensionType, "Select", typeArguments, source, selectBody);
    }

    private sealed class PropertySelector
    {
        public PropertyInfo Property { get; }
        public QueryLayer? NextLayer { get; }
        public FieldSelectors? ChildSelectors { get; }

        public PropertySelector(PropertyInfo property, QueryLayer? nextLayer = null, FieldSelectors? childSelectors = null)
        {
            ArgumentNullException.ThrowIfNull(property);

            Property = property;
            NextLayer = nextLayer;
            ChildSelectors = childSelectors;
        }

        public override string ToString()
        {
            return $"Property: {(NextLayer != null ? $"{Property.Name}..." : Property.Name)}";
        }
    }
}
