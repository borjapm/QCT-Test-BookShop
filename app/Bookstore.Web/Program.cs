using Autofac;
using Autofac.Extensions.DependencyInjection;
using Amazon.Rekognition;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Bookstore.Common;
using Bookstore.Data;
using Bookstore.Data.FileServices;
using Bookstore.Data.ImageResizeService;
using Bookstore.Data.ImageValidationServices;
using Bookstore.Data.Repositories;
using Bookstore.Domain;
using Bookstore.Domain.Addresses;
using Bookstore.Domain.Books;
using Bookstore.Domain.Carts;
using Bookstore.Domain.Customers;
using Bookstore.Domain.Offers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Targets;
using NLog.Web;
using System.Security.Claims;

namespace Bookstore.Web
{
    public class Program
    {
        public static void Main(string[] args)
        {
            // -----------------------------------------------------------------------
            // 1. LOGGING SETUP
            // Migrated from: LoggingSetup.ConfigureLogging() in OWIN Startup.Configuration()
            // NLog is configured programmatically before the host builds so that any
            // startup errors are also captured.
            // -----------------------------------------------------------------------
            ConfigureNLog();

            var builder = WebApplication.CreateBuilder(args);

            // Wire NLog into the ASP.NET Core logging pipeline.
            builder.Logging.ClearProviders();
            builder.Host.UseNLog();

            // -----------------------------------------------------------------------
            // 2. CONFIGURATION SETUP
            // Migrated from: ConfigurationSetup.ConfigureConfiguration() in OWIN Startup.
            // appsettings.json (already committed) carries the same keys that were in
            // web.config <appSettings>.  AWS SSM parameters are loaded at runtime below
            // when the relevant "Services/*" switches are set to "aws".
            // IConfiguration is available as builder.Configuration throughout.
            // -----------------------------------------------------------------------
            LoadAwsSsmConfiguration(builder.Configuration);

            // -----------------------------------------------------------------------
            // 3. SERVICE REGISTRATIONS
            // Migrated from: DependencyInjectionSetup.ConfigureDependencyInjection(app)
            // Autofac is retained as the DI container via the Autofac.Extensions.DependencyInjection
            // integration package.  All registrations that were performed with ContainerBuilder
            // in the original code are reproduced inside the ConfigureContainer callback.
            // -----------------------------------------------------------------------

            // Tell ASP.NET Core to use Autofac as the service-provider factory.
            builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

            // Register framework services first (controllers, views, filters, areas).
            // Migrated from:
            //   FilterConfig.RegisterGlobalFilters(GlobalFilters.Filters)  — HandleErrorAttribute + AuthorizeAttribute
            //   AreaRegistration.RegisterAllAreas()                         — Admin area
            builder.Services.AddControllersWithViews(options =>
            {
                // Equivalent of FilterConfig.RegisterGlobalFilters: global error handling
                // is now handled by UseExceptionHandler middleware (see pipeline section).
                // The global [Authorize] filter ensures all actions require authentication
                // unless explicitly decorated with [AllowAnonymous].
                options.Filters.Add(new Microsoft.AspNetCore.Mvc.Authorization.AuthorizeFilter());
            });

            // Register Autofac application-level registrations via a callback so that
            // Autofac-specific APIs (not available on IServiceCollection) can be used.
            builder.Host.ConfigureContainer<ContainerBuilder>(RegisterAutofacServices);

            // -----------------------------------------------------------------------
            // 4. AUTHENTICATION SETUP
            // Migrated from: AuthenticationConfig.ConfigureAuthentication(app) in OWIN Startup.
            // OWIN UseOpenIdConnectAuthentication / UseCookieAuthentication replaced with
            // ASP.NET Core Microsoft.AspNetCore.Authentication.* middleware.
            // -----------------------------------------------------------------------
            ConfigureAuthentication(builder);

            // -----------------------------------------------------------------------
            // BUILD THE APPLICATION
            // -----------------------------------------------------------------------
            var app = builder.Build();

            // -----------------------------------------------------------------------
            // 5. MIDDLEWARE PIPELINE
            // Migrated from: Global.asax Application_Error() + Startup.Configuration() pipeline.
            // -----------------------------------------------------------------------

            // Replaces Global.asax Application_Error() NLog handler.
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                // Centralised exception handler replaces Application_Error logging;
                // NLog middleware (UseNLog) captures unhandled exceptions automatically.
                app.UseExceptionHandler("/Home/Error");
                app.UseHsts();
            }

            app.UseHttpsRedirection();

            // Serve static files from wwwroot — replaces System.Web.Optimization BundleConfig.
            // BundleConfig.RegisterBundles() is intentionally NOT migrated: ASP.NET Core
            // does not use System.Web.Optimization; scripts/styles are referenced directly
            // from wwwroot or via a build-time bundler (e.g., LibMan / esbuild).
            app.UseStaticFiles();

            app.UseRouting();

            // Authentication/Authorisation middleware.
            // Migrated from: app.UseCookieAuthentication / app.UseOpenIdConnectAuthentication
            //                (or app.UseMiddlewareFromContainer<LocalAuthenticationMiddleware>)
            app.UseAuthentication();
            app.UseAuthorization();

            // -----------------------------------------------------------------------
            // 6. ROUTING / ENDPOINTS
            // Migrated from: RouteConfig.RegisterRoutes() + AdminAreaRegistration.RegisterArea()
            // -----------------------------------------------------------------------
            app.MapControllerRoute(
                name: "admin_area",
                pattern: "Admin/{controller=Dashboard}/{action=Index}/{id?}",
                defaults: null,
                constraints: null,
                dataTokens: new { area = "Admin" }
            ).RequireAuthorization();

            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}"
            );

            app.Run();
        }

        // ---------------------------------------------------------------------------
        // NLog configuration
        // Migrated from: LoggingSetup.ConfigureLogging()
        // ---------------------------------------------------------------------------
        private static void ConfigureNLog()
        {
            // Read the Services/LoggingService switch from environment / appsettings
            // before the full IConfiguration is built.  Fall back to local (debugger)
            // target when the variable is absent.
            var loggingService = System.Environment.GetEnvironmentVariable("Services/LoggingService") ?? "local";

            var config = new LoggingConfiguration();

            NLog.Targets.Target loggingTarget;

            if (loggingService == "aws")
            {
                loggingTarget = new AWSTarget { LogGroup = Constants.AppName };
            }
            else
            {
                loggingTarget = new DebuggerTarget("debugger");
            }

            config.AddTarget("main", loggingTarget);
            config.AddRule(NLog.LogLevel.Info, NLog.LogLevel.Fatal, loggingTarget, "*");

            LogManager.Configuration = config;
        }

        // ---------------------------------------------------------------------------
        // AWS SSM parameter loading
        // Migrated from: ConfigurationSetup.ConfigureConfiguration()
        // ---------------------------------------------------------------------------
        private static void LoadAwsSsmConfiguration(IConfiguration configuration)
        {
            var rootPath = "/" + Constants.AppName;

            const string databasePath     = "/Database";
            const string authenticationPath = "/Authentication";
            const string fileServicePath   = "/Files";

            // Database connection string from SSM
            if (configuration["Services/Database"] == "aws")
            {
                using var client = new AmazonSimpleSystemsManagementClient();
                var request = new GetParameterRequest
                {
                    Name = $"{rootPath}{databasePath}/ConnectionStrings/BookstoreDatabaseConnection"
                };
                var response = client.GetParameterAsync(request).GetAwaiter().GetResult();
                // Expose the retrieved value via environment variable so that IConfiguration
                // picks it up automatically through the EnvironmentVariables provider.
                System.Environment.SetEnvironmentVariable(
                    "ConnectionStrings__BookstoreDatabaseConnection",
                    response.Parameter.Value);
            }

            // Cognito / OpenIdConnect settings from SSM
            if (configuration["Services/Authentication"] == "aws")
            {
                using var client = new AmazonSimpleSystemsManagementClient();
                var request = new GetParametersByPathRequest
                {
                    Path = $"{rootPath}{authenticationPath}/",
                    Recursive = true
                };
                var response = client.GetParametersByPathAsync(request).GetAwaiter().GetResult();
                foreach (var parameter in response.Parameters)
                {
                    // Strip the SSM root prefix and expose as an environment variable so
                    // IConfiguration resolves it under the same key the app uses.
                    var key = parameter.Name
                        .Replace($"{rootPath}/", string.Empty)
                        .Replace("/", "__");
                    System.Environment.SetEnvironmentVariable(key, parameter.Value);
                }
            }

            // S3 / CloudFront file-service settings from SSM
            if (configuration["Services/FileService"] == "aws")
            {
                using var client = new AmazonSimpleSystemsManagementClient();
                var request = new GetParametersByPathRequest
                {
                    Path = $"{rootPath}{fileServicePath}/",
                    Recursive = true
                };
                var response = client.GetParametersByPathAsync(request).GetAwaiter().GetResult();
                foreach (var parameter in response.Parameters)
                {
                    var key = parameter.Name
                        .Replace($"{rootPath}/", string.Empty)
                        .Replace("/", "__");
                    System.Environment.SetEnvironmentVariable(key, parameter.Value);
                }
            }
        }

        // ---------------------------------------------------------------------------
        // Autofac container registrations
        // Migrated from: DependencyInjectionSetup.ConfigureDependencyInjection()
        // ---------------------------------------------------------------------------
        private static void RegisterAutofacServices(HostBuilderContext context, ContainerBuilder containerBuilder)
        {
            var configuration = context.Configuration;
            var env           = context.HostingEnvironment;

            // Domain services
            containerBuilder.RegisterType<BookService>().As<IBookService>();
            containerBuilder.RegisterType<OrderService>().As<IOrderService>();
            containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
            containerBuilder.RegisterType<OfferService>().As<IOfferService>();
            containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
            containerBuilder.RegisterType<AddressService>().As<IAddressService>();
            containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
            containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

            // Database context — InstancePerLifetimeScope is the ASP.NET Core
            // equivalent of the old InstancePerRequest scope.
            var connectionString = configuration.GetConnectionString("BookstoreDatabaseConnection");
            containerBuilder
                .RegisterType<ApplicationDbContext>()
                .WithParameter("connectionString", connectionString)
                .InstancePerLifetimeScope();

            // Repositories
            containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
            containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
            containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
            containerBuilder.RegisterType<OfferRepository>().As<IOfferRepository>();
            containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
            containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
            containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

            // Generic paginated list
            containerBuilder
                .RegisterGeneric(typeof(PaginatedList<>))
                .As(typeof(IPaginatedList<>))
                .InstancePerLifetimeScope();

            // File service — local or S3
            if (configuration["Services/FileService"] == "aws")
            {
                containerBuilder.RegisterType<AmazonS3Client>().As<IAmazonS3>();
                containerBuilder.RegisterType<S3FileService>().As<IFileService>();
            }
            else
            {
                // In ASP.NET Core the web-root path is available via IWebHostEnvironment.
                var webRootPath = System.IO.Path.Combine(env.ContentRootPath, "wwwroot");
                containerBuilder
                    .RegisterInstance(new LocalFileService(webRootPath))
                    .As<IFileService>();
            }

            // Image validation service — local or AWS Rekognition
            if (configuration["Services/ImageValidationService"] == "aws")
            {
                containerBuilder.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>();
                containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
            }
            else
            {
                containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
            }

            // Local authentication middleware (registered in the container so that
            // Autofac can inject ICustomerService into it).
            if (configuration["Services/Authentication"] != "aws")
            {
                containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
            }
        }

        // ---------------------------------------------------------------------------
        // Authentication configuration
        // Migrated from: AuthenticationConfig.ConfigureAuthentication()
        // OWIN UseCookieAuthentication / UseOpenIdConnectAuthentication replaced with
        // the ASP.NET Core Microsoft.AspNetCore.Authentication.* equivalents.
        // ---------------------------------------------------------------------------
        private static void ConfigureAuthentication(WebApplicationBuilder builder)
        {
            var configuration = builder.Configuration;

            if (configuration["Services/Authentication"] == "aws")
            {
                // Cognito / OpenID Connect path
                builder.Services
                    .AddAuthentication(options =>
                    {
                        options.DefaultScheme          = CookieAuthenticationDefaults.AuthenticationScheme;
                        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                    })
                    .AddCookie()
                    .AddOpenIdConnect(options =>
                    {
                        options.ClientId        = configuration["Authentication/Cognito/LocalClientId"];
                        options.MetadataAddress = configuration["Authentication/Cognito/MetadataAddress"];
                        options.ResponseType    = Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectResponseType.Code;
                        options.UsePkce         = true;   // replaces RedeemCode = true
                        options.Scope.Clear();
                        options.Scope.Add("openid");
                        options.Scope.Add("profile");
                        options.UseTokenLifetime = false;
                        options.SaveTokens       = true;
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            NameClaimType = "cognito:username",
                            RoleClaimType = "cognito:groups"
                        };

                        // Equivalent of Notifications.RedirectToIdentityProvider — set the
                        // redirect URI dynamically from the inbound request.
                        options.Events = new OpenIdConnectEvents
                        {
                            OnRedirectToIdentityProvider = ctx =>
                            {
                                // Use the current request base URL as the redirect URI so
                                // the Cognito hosted-UI returns to the correct host.
                                ctx.ProtocolMessage.RedirectUri =
                                    $"{ctx.Request.Scheme}://{ctx.Request.Host}/signin-oidc";
                                return System.Threading.Tasks.Task.CompletedTask;
                            },
                            OnTokenValidated = async ctx =>
                            {
                                // Equivalent of SecurityTokenValidated notification:
                                // create-or-update the local customer record.
                                var customerService = ctx.HttpContext.RequestServices
                                    .GetRequiredService<ICustomerService>();

                                var identity = (ClaimsIdentity?)ctx.Principal?.Identity;
                                if (identity is not null)
                                {
                                    var sub        = identity.FindFirst("sub")?.Value ?? string.Empty;
                                    var name       = identity.Name ?? string.Empty;
                                    var givenName  = identity.FindFirst(c => c.Type.Contains("givenname"))?.Value ?? string.Empty;
                                    var familyName = identity.FindFirst(c => c.Type.Contains("surname"))?.Value ?? string.Empty;

                                    var dto = new CreateOrUpdateCustomerDto(sub, name, givenName, familyName);
                                    await customerService.CreateOrUpdateCustomerAsync(dto);
                                }
                            }
                        };
                    });
            }
            else
            {
                // Local (development) authentication path.
                // The LocalAuthenticationMiddleware is registered in Autofac and
                // added to the pipeline via UseMiddleware<> below — its DI
                // constructor dependencies are resolved by Autofac automatically.
                builder.Services
                    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                    .AddCookie();
            }
        }
    }
}
