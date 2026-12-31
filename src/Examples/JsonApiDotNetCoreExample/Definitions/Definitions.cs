using JsonApiDotNetCoreExample.Models;

namespace JsonApiDotNetCoreExample.Definitions;

public sealed class AbstractTodoItemDefinition : LoggingResourceDefinition<AbstractTodoItem, long>;

public sealed class BaseTodoItemDefinition : LoggingResourceDefinition<BaseTodoItem, long>;

public sealed class DerivedTodoItemDefinition : LoggingResourceDefinition<DerivedTodoItem, long>;

public sealed class OtherDerivedTodoItemDefinition : LoggingResourceDefinition<OtherDerivedTodoItem, long>;
