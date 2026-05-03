using Microsoft.Extensions.Configuration;

namespace Bookstore.Web
{
    /// <summary>
    /// Static helper that exposes the ASP.NET Core <see cref="IConfiguration"/> instance
    /// to legacy code that previously relied on System.Configuration.ConfigurationManager.
    /// Set early in Program.cs via: ConfigurationManager.Configuration = builder.Configuration;
    /// </summary>
    public class ConfigurationManager
    {
        public static IConfiguration Configuration { get; set; }
    }
}
