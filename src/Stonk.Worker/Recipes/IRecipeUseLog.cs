using Stonk.Core.Rules;

namespace Stonk.Worker.Recipes;

/// <summary>
/// Where the recipe a day was traded by is written down: the virtual account puts
/// it in the day's virtual result (docs/recipes.md), so a recipe's evidence can be
/// compared with what it did in virtual fills. It records only; it decides nothing.
/// </summary>
public interface IRecipeUseLog
{
    /// <summary>
    /// Notes that <paramref name="recipe"/>'s rule trades <paramref name="marketDate"/>,
    /// from the bar starting at <paramref name="barTime"/>. Returns <c>true</c> once the
    /// day's record holds it, so the caller may stop telling; <c>false</c> when it could
    /// not be noted yet (for example the virtual day is not open), to be told again.
    /// </summary>
    bool RecipeInUse(DateOnly marketDate, Recipe recipe, TimeOnly barTime);
}
