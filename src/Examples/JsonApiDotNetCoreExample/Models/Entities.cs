using System.ComponentModel.DataAnnotations;
using JsonApiDotNetCore.Resources;
using JsonApiDotNetCore.Resources.Annotations;

namespace JsonApiDotNetCoreExample.Models;

[Resource]
public abstract class AbstractTodoItem : Identifiable<long>
{
    [Attr] [Required] public int? Priority { get; set; }
}

[Resource]
public class BaseTodoItem : AbstractTodoItem
{
    [Attr] public long? DurationInHours { get; set; }
}

[Resource]
public sealed class DerivedTodoItem : BaseTodoItem
{
    [Attr] public string Description { get; set; } = null!;
}

[Resource]
public sealed class OtherDerivedTodoItem : BaseTodoItem
{
    [Attr] public string OtherDescription { get; set; } = null!;
}
