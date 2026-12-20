using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace MapLarge.FileBrowser.Infrastructure;

/// <summary>
/// For actions that stream the request body themselves (the upload endpoint).
///
/// Before an action runs, MVC builds "value providers" for model binding, and the form value provider
/// reads (and buffers) the entire multipart body as soon as the request looks like a form, even if
/// the action only binds query-string values. The body is then already consumed when our streaming
/// MultipartReader gets to it. Removing the form-based providers for this action prevents that.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class DisableFormValueModelBindingAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        context.ValueProviderFactories.RemoveType<FormValueProviderFactory>();
        context.ValueProviderFactories.RemoveType<FormFileValueProviderFactory>();
        context.ValueProviderFactories.RemoveType<JQueryFormValueProviderFactory>();
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
