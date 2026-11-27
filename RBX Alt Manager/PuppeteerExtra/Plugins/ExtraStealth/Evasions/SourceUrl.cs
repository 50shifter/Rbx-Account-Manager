using System.Reflection;
using System.Threading.Tasks;
using PuppeteerSharp;

namespace PuppeteerExtraSharp.Plugins.ExtraStealth.Evasions
{
    public class SourceUrl : PuppeteerExtraPlugin
    {
        public SourceUrl()
            : base("SourceUrl")
        {
        }

        protected internal override Task OnPageCreatedAsync(IPage page)
        {
            // The evaluation-suffix internal of PuppeteerSharp was renamed/removed in 20.x;
            // every step below is null-guarded, so this is a no-op on versions where the
            // internal field no longer exists instead of a crash.
            PropertyInfo mainWordProperty = page.MainFrame.GetType().GetProperty("MainWorld", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            if (mainWordProperty == null) return Task.CompletedTask;
            MethodInfo mainWordGetters = mainWordProperty.GetGetMethod(true);

            page.Load += async (s, e2) =>
            {
                object mainWord = mainWordGetters.Invoke(page.MainFrame, null);
                FieldInfo contextField = mainWord.GetType()
                    .GetField("_contextResolveTaskWrapper", BindingFlags.NonPublic | BindingFlags.Instance);
                if (contextField != null)
                {
                    var context = (TaskCompletionSource<ExecutionContext>)contextField.GetValue(mainWord);
                    ExecutionContext execution = await context.Task;
                    FieldInfo suffixField = execution.GetType()
                        .GetField("EvaluationScriptSuffix", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (suffixField != null)
                        suffixField.SetValue(execution, "//# sourceURL=''");
                }
            };

            return Task.CompletedTask;
        }
    }
}
