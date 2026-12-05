using System.Reflection;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.JavaScriptInjector.Configuration;
using Jellyfin.Plugin.JavaScriptInjector.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JavaScriptInjector.Controllers
{
    [ApiController]
    [Route("JavaScriptInjector")]
    public class JavaScriptInjectorController : ControllerBase
    {
        // Allowlist of vendored config-page assets (CodeMirror 5, for the code editor
        // on the config page). Keyed by the filename requested in the URL so an
        // arbitrary path can never be used to read other embedded resources.
        private static readonly Dictionary<string, string> VendorAssets = new()
        {
            ["codemirror.min.js"] = "Configuration.vendor.codemirror.codemirror.min.js",
            ["codemirror.min.css"] = "Configuration.vendor.codemirror.codemirror.min.css",
            ["javascript.min.js"] = "Configuration.vendor.codemirror.javascript.min.js",
            ["matchbrackets.min.js"] = "Configuration.vendor.codemirror.matchbrackets.min.js",
            ["closebrackets.min.js"] = "Configuration.vendor.codemirror.closebrackets.min.js",
            ["active-line.min.js"] = "Configuration.vendor.codemirror.active-line.min.js",
            ["material-darker.min.css"] = "Configuration.vendor.codemirror.material-darker.min.css",
            ["lint.min.js"] = "Configuration.vendor.codemirror.lint.min.js",
            ["lint.min.css"] = "Configuration.vendor.codemirror.lint.min.css",
            ["javascript-lint.min.js"] = "Configuration.vendor.codemirror.javascript-lint.min.js",
            ["jshint.min.js"] = "Configuration.vendor.codemirror.jshint.min.js",
        };

        /// <summary>
        /// Serves vendored, config-page-only static assets (currently CodeMirror 5,
        /// for the script code editor) from embedded resources, so the config page
        /// doesn't depend on a CDN. Not used by the injected client scripts.
        /// </summary>
        [HttpGet("vendor/{fileName}")]
        [AllowAnonymous]
        public ActionResult GetVendorAsset(string fileName)
        {
            if (!VendorAssets.TryGetValue(fileName, out var resourceSuffix))
            {
                return NotFound();
            }

            var assembly = Assembly.GetExecutingAssembly();
            // Embedded resource logical names are rooted at the assembly's RootNamespace
            // ("Jellyfin.Plugin.JavaScriptInjector"), not this controller's own namespace.
            var resourceName = $"Jellyfin.Plugin.JavaScriptInjector.{resourceSuffix}";
            var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                return NotFound();
            }

            var contentType = fileName.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
                ? "text/css"
                : "application/javascript";

            Response.Headers["Cache-Control"] = "public, max-age=31536000, immutable";
            return new FileStreamResult(stream, contentType);
        }

        /// <summary>
        /// Serves the config page's stylesheet from an embedded resource. Kept as a
        /// separate file (rather than an inline &lt;style&gt; tag) because Jellyfin's
        /// dashboard strips &lt;style&gt; tags when it injects the fetched config page
        /// HTML into the SPA; the config page loads this via a JS-created &lt;link&gt;.
        /// </summary>
        [HttpGet("Configuration/configPage.css")]
        [AllowAnonymous]
        public ActionResult GetConfigPageStylesheet()
        {
            var assembly = Assembly.GetExecutingAssembly();
            var resourceName = "Jellyfin.Plugin.JavaScriptInjector.Configuration.configPage.css";
            var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                return NotFound();
            }

            // Unversioned URL, so revalidate instead of caching long-term.
            Response.Headers["Cache-Control"] = "no-cache";
            return new FileStreamResult(stream, "text/css");
        }

        /// <summary>
        /// This endpoint provides scripts that do NOT require authentication.
        /// It is accessible to everyone, including users on the login page.
        /// </summary>
        [HttpGet("public.js")]
        [Produces("application/javascript")]
        [AllowAnonymous]
        public ActionResult GetPublicScript([FromQuery] string? v = null)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null)
            {
                return Content("/* Plugin configuration not loaded. */", "application/javascript");
            }
            // Generate script content for public (non-authenticated) scripts
            return GenerateScript(config, false);
        }

        /// <summary>
        /// This endpoint provides scripts that DO require authentication.
        /// The [Authorize] attribute ensures that only logged-in users can access it.
        /// </summary>
        [HttpGet("private.js")]
        [Produces("application/javascript")]
        [Authorize]
        public ActionResult GetPrivateScript([FromQuery] string? v = null)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null)
            {
                return Content("/* Plugin configuration not loaded. */", "application/javascript");
            }
            // Generate script content for private (authenticated) scripts
            return GenerateScript(config, true);
        }

        /// <summary>
        /// Emits loader code for entries that need their own script element (a src, or
        /// inline modules, since import is not valid inside the classic-script wrapper).
        /// </summary>
        /// <returns>True if the entry was handled here.</returns>
        private static bool AppendExternalScript(StringBuilder builder, CustomJavaScriptEntry entry, bool allowExternal)
        {
            var hasSrc = !string.IsNullOrWhiteSpace(entry.Src);
            if (!hasSrc && !entry.Module)
            {
                return false;
            }

            if (hasSrc && !JavaScriptRegistrationService.IsValidSrc(entry.Src))
            {
                builder.AppendLine($"console.error('JavaScript Injector: skipped script with invalid src', {JsonSerializer.Serialize(entry.Name)});");
                return true;
            }

            if (hasSrc && !allowExternal && JavaScriptRegistrationService.IsExternalSrc(entry.Src))
            {
                builder.AppendLine($"console.warn('JavaScript Injector: skipped external script URL (enable \"Allow external script URLs\" in the plugin settings to load it)', {JsonSerializer.Serialize(entry.Name)});");
                return true;
            }

            if (!hasSrc && string.IsNullOrWhiteSpace(entry.Script))
            {
                return true;
            }

            builder.AppendLine($"/* {(hasSrc ? "External" : "Module")} Script: {SafeComment(entry.Name)} */");
            builder.AppendLine("(function() { try {");
            builder.AppendLine("var s = document.createElement('script');");
            if (entry.Module)
            {
                builder.AppendLine("s.type = 'module';");
            }

            builder.AppendLine(hasSrc
                ? $"s.src = {JsonSerializer.Serialize(entry.Src.Trim())};"
                : $"s.textContent = {JsonSerializer.Serialize(entry.Script)};");
            builder.AppendLine("document.head.appendChild(s);");
            builder.AppendLine("} catch (e) { console.error('Error loading script:', e); } })();");
            return true;
        }

        /// <summary>
        /// Emits an inline (classic) script as its own &lt;script&gt; element rather than
        /// concatenating it into the bundle. Each element is parsed separately, so a
        /// syntax error in one script can no longer stop every other script in the
        /// bundle from running. Inserted inline scripts execute synchronously on
        /// appendChild, so run order and timing are unchanged.
        /// </summary>
        private static void AppendInlineScript(StringBuilder builder, CustomJavaScriptEntry entry, string label, string errorMessage)
        {
            if (string.IsNullOrWhiteSpace(entry.Script))
            {
                return;
            }

            // The user's code plus its runtime try/catch. Names only ever reach the JS as
            // JSON-encoded string literals or sanitized comments, so quotes, "*/" or
            // newlines in a name can't break the generated code.
            var wrapped = new StringBuilder();
            wrapped.AppendLine("(function() { try {");
            wrapped.AppendLine(entry.Script);
            wrapped.AppendLine($"}} catch (e) {{ console.error({JsonSerializer.Serialize(errorMessage)}, e); }} }})();");
            // Names the script in devtools, so a syntax error points at the script that has it.
            wrapped.Append("//# sourceURL=JavaScriptInjector/").Append(SafeSourceUrlName(entry.Name)).Append(".js");

            builder.AppendLine($"/* {SafeComment(label)} */");
            builder.AppendLine("(function() { try {");
            builder.AppendLine($"var code = {JsonSerializer.Serialize(wrapped.ToString())};");
            // Parse first so a syntax error is reported against the script's name; browsers
            // otherwise report it at this loader's appendChild call. new Function only parses
            // the code (it is never called). If eval is blocked by a CSP it throws EvalError,
            // and the script is inserted anyway, as before.
            builder.AppendLine("try { new Function(code); } catch (e) { if (e instanceof SyntaxError) {");
            builder.AppendLine($"console.error({JsonSerializer.Serialize($"JavaScript Injector: skipped \"{entry.Name}\" because it has a syntax error:")}, e.message); return; }} }}");
            builder.AppendLine("var s = document.createElement('script');");
            builder.AppendLine("s.textContent = code;");
            builder.AppendLine("document.head.appendChild(s);");
            builder.AppendLine($"}} catch (e) {{ console.error({JsonSerializer.Serialize(errorMessage)}, e); }} }})();");
        }

        /// <summary>
        /// Makes text safe to place inside a /* */ block comment.
        /// </summary>
        private static string SafeComment(string text)
        {
            return text.Replace("*/", "* /", StringComparison.Ordinal)
                .Replace('\r', ' ')
                .Replace('\n', ' ');
        }

        /// <summary>
        /// Reduces a script name to characters that are safe in a sourceURL comment.
        /// </summary>
        private static string SafeSourceUrlName(string name)
        {
            var chars = name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray();
            var result = new string(chars).Trim('_');
            return result.Length == 0 ? "script" : result;
        }

        /// <summary>
        /// Helper method to generate the JavaScript content based on the authentication requirement.
        /// </summary>
        /// <param name="config">The plugin configuration.</param>
        /// <param name="requiresAuth">A boolean indicating whether to filter for scripts that require authentication.</param>
        /// <returns>An ActionResult containing the JavaScript code.</returns>
        private ActionResult GenerateScript(PluginConfiguration config, bool requiresAuth)
        {
            if (config == null)
            {
                return Content("/* Plugin configuration not loaded. */", "application/javascript");
            }

            var scriptBuilder = new StringBuilder();

            // Filter user scripts based on whether they are enabled and match the authentication requirement
            var userScriptsToInject = config.CustomJavaScripts
                .Where(s => s.Enabled && s.RequiresAuthentication == requiresAuth);

            foreach (var scriptEntry in userScriptsToInject)
            {
                if (AppendExternalScript(scriptBuilder, scriptEntry, config.AllowExternalScriptUrls))
                {
                    continue;
                }

                AppendInlineScript(
                    scriptBuilder,
                    scriptEntry,
                    $"User Script: {scriptEntry.Name}",
                    $"Error in Injected JavaScript [\"{scriptEntry.Name}\"]:");
            }

            // Filter plugin scripts based on whether they are enabled and match the authentication requirement
            var pluginScriptsToInject = config.PluginJavaScripts
                .Where(s => s.Enabled && s.RequiresAuthentication == requiresAuth);

            foreach (var scriptEntry in pluginScriptsToInject)
            {
                if (AppendExternalScript(scriptBuilder, scriptEntry, config.AllowExternalScriptUrls))
                {
                    continue;
                }

                AppendInlineScript(
                    scriptBuilder,
                    scriptEntry,
                    $"Plugin Script: {scriptEntry.Name} (from {scriptEntry.PluginName})",
                    $"Error in Plugin JavaScript [\"{scriptEntry.Name}\" from \"{scriptEntry.PluginName}\"]:");
            }

            return Content(scriptBuilder.ToString(), "application/javascript");
        }
    }
}
