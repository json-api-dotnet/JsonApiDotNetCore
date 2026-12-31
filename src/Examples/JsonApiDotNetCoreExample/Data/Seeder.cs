using JetBrains.Annotations;
using JsonApiDotNetCoreExample.Models;

namespace JsonApiDotNetCoreExample.Data;

[UsedImplicitly(ImplicitUseKindFlags.InstantiatedNoFixedConstructorSignature)]
internal sealed class Seeder
{
    public static async Task CreateSampleDataAsync(AppDbContext dbContext)
    {
        dbContext.BaseTodoItems.Add(new BaseTodoItem
        {
            Priority = 2,
            DurationInHours = 2
        });

        dbContext.DerivedTodoItems.Add(new DerivedTodoItem
        {
            Description = "Derived TodoItem",
            Priority = 3,
            DurationInHours = 1
        });

        dbContext.OtherDerivedTodoItems.Add(new OtherDerivedTodoItem
        {
            OtherDescription = "Other Derived TodoItem",
            Priority = 1,
            DurationInHours = 3
        });

        await dbContext.SaveChangesAsync();
    }
}
