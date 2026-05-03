using Amazon.Rekognition;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BobsBookstoreClassic.Data;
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
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using NLog;

using NLog.Config;
using NLog.Targets;
using NLog.Web;

namespace Bookstore.Web
{
    public class Program
    {
        public static void Main(string[] args)
        {
            // -----------------------------------------------------------------------
            // Step 1: Configure NLog early so logging works before host is built
            // -----------------------------------------------------------------------
            var nlogConfig = new LoggingConfiguration();
            NLog.Targets.Target loggingTarget;

            // NOTE: BookstoreConfiguration reads from appsettings.json keys via
            // ConfigurationManager.AppSettings at construction time.  The
            // WebApplication builder will later set ConfigurationManager.Configuration
            // so that any post-build code can also use IConfiguration directly.
            // For pre-build decisions we rely on appsettings.json being loaded by
            // the default builder (it always is) and then pushed into
            // BookstoreConfiguration via the ConfigurationManager shim below.

            var builder = WebApplication.CreateBuilder(args);

            // -----------------------------------------------------------------------
            // Step 2: Expose IConfiguration via the ConfigurationManager shim so that
            //         BookstoreConfiguration and any other code that uses
            //         ConfigurationManager.Configuration can access it.
            // -----------------------------------------------------------------------
            ConfigurationManager.Configuration = builder.Configuration;

            // Seed BookstoreConfiguration from IConfiguration so GetSetting() works
            // for all keys present in appsettings.json / environment variables.
            foreach (var kvp in builder.Configuration.AsEnumerable())
            {
                if (kvp.Value != null)
                {
                    BookstoreConfiguration.AddSetting(kvp.Key, kvp.Value);
                }
            }

            // Connection strings section
            var defaultConnStr = builder.Configuration.GetConnectionString("BookstoreDatabaseConnection");
            if (!string.IsNullOrEmpty(defaultConnStr))
            {
                BookstoreConfiguration.AddConnectionString("BookstoreDatabaseConnection", defaultConnStr);
            }

            // -----------------------------------------------------------------------
            // Step 3: Configure NLog (migrated from App_Start/LoggingSetup.cs)
            // -----------------------------------------------------------------------
            loggingTarget = new NLog.Targets.DebuggerTarget();

            nlogConfig.AddTarget("aws", loggingTarget);
            nlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
            LogManager.Configuration = nlogConfig;

            builder.Logging.ClearProviders();
            builder.Host.UseNLog();

            // -----------------------------------------------------------------------
            // Step 4: Load AWS SSM parameters (migrated from App_Start/ConfigurationSetup.cs)
            // -----------------------------------------------------------------------
            var rootPath = "/" + Constants.AppName;
            const string databasePath = "/Database";
            const string authenticationPath = "/Authentication";
            const string fileServicePath = "/Files";

            if (BookstoreConfiguration.GetSetting("Services/Database") == "aws")
            {
                using var ssmClient = new AmazonSimpleSystemsManagementClient();
                var request = new GetParameterRequest
                {
                    Name = $"{rootPath}{databasePath}/ConnectionStrings/BookstoreDatabaseConnection"
                };
                var response = ssmClient.GetParameterAsync(request).Result;
                var settingKey = response.Parameter.Name.Replace($"{rootPath}{databasePath}/", string.Empty);
                BookstoreConfiguration.AddSetting(settingKey, response.Parameter.Value);
                BookstoreConfiguration.AddConnectionString("BookstoreDatabaseConnection", response.Parameter.Value);
            }

            if (BookstoreConfiguration.GetSetting("Services/Authentication") == "aws")
            {
                using var ssmClient = new AmazonSimpleSystemsManagementClient();
                var request = new GetParametersByPathRequest
                {
                    Path = $"{rootPath}{authenticationPath}/",
                    Recursive = true
                };
                var response = ssmClient.GetParametersByPathAsync(request).Result;
                foreach (var parameter in response.Parameters)
                {
                    BookstoreConfiguration.AddSetting(
                        parameter.Name.Replace($"{rootPath}/", string.Empty),
                        parameter.Value);
                }
            }

            if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
            {
using var ssmClient = new AmazonSimpleSystemsManagementClient();
                var request = new GetParametersByPathRequest
                {
                    Path = $"{rootPath}{fileServicePath}/",
                    Recursive = true
                };
                var response = ssmClient.GetParametersByPathAsync(request).Result;
                foreach (var parameter in response.Parameters)
                {
                    BookstoreConfiguration.AddSetting(
                        parameter.Name.Replace($"{rootPath}/", string.Empty),
                        parameter.Value);
                }
            }

            // -----------------------------------------------------------------------
            // Step 5: Register MVC services with global filters
            //         (migrated from App_Start/FilterConfig.cs)
            // -----------------------------------------------------------------------
            builder.Services.AddControllersWithViews(options =>
            {


                // Global AuthorizeFilter — requires all controllers/actions to be authenticated
                // unless decorated with [AllowAnonymous]
                var policy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .Build();
                options.Filters.Add(new AuthorizeFilter(policy));
            });

            // -----------------------------------------------------------------------
            // Step 6: Configure Authentication
            //         (migrated from App_Start/AuthenticationSetup.cs)
            // -----------------------------------------------------------------------
            var isAwsAuth = BookstoreConfiguration.GetSetting("Services/Authentication") == "aws";

            if (isAwsAuth)
            {
                // AWS Cognito OpenIdConnect + Cookie authentication
                builder.Services
                    .AddAuthentication(options =>
                    {
                        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
                    })
                    .AddCookie()
                    .AddOpenIdConnect(options =>
                    {
                        options.ClientId = BookstoreConfiguration.GetSetting("Authentication/Cognito/LocalClientId");
                        options.MetadataAddress = BookstoreConfiguration.GetSetting("Authentication/Cognito/MetadataAddress");
                        options.ResponseType = "code";
                        options.SaveTokens = true;
                        options.UseTokenLifetime = false;
                        options.Scope.Clear();
                        options.Scope.Add("openid");
                        options.Scope.Add("profile");
                        options.TokenValidationParameters = new TokenValidationParameters
                        {
                            NameClaimType = "cognito:username",
                            RoleClaimType = "cognito:groups"
                        };
                        options.Events = new OpenIdConnectEvents
                        {
                            OnRedirectToIdentityProvider = context =>
                            {
                                // Preserve the redirect URI for Cognito round-trips
                                context.ProtocolMessage.RedirectUri = context.ProtocolMessage.RedirectUri;
                                return System.Threading.Tasks.Task.CompletedTask;
                            },
                            OnTokenValidated = async context =>
                            {
                                // Create or update the customer record on successful sign-in
                                var customerService = context.HttpContext.RequestServices
                                    .GetRequiredService<ICustomerService>();

                                var identity = (System.Security.Claims.ClaimsIdentity)context.Principal!.Identity!;

                                var dto = new CreateOrUpdateCustomerDto(
                                    identity.FindFirst("nameidentifier")?.Value
                                        ?? identity.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                                        ?? string.Empty,
                                    identity.Name ?? string.Empty,
                                    identity.FindFirst(c => c.Type.Contains("givenname"))?.Value ?? string.Empty,
                                    identity.FindFirst(c => c.Type.Contains("surname"))?.Value ?? string.Empty);

                                await customerService.CreateOrUpdateCustomerAsync(dto);
                            }
                        };
                    });
            }
            else
            {
                // Local cookie-only authentication (LocalAuthenticationMiddleware handles sign-in)
                builder.Services
                    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                    .AddCookie();
            }

            builder.Services.AddAuthorization();

            // -----------------------------------------------------------------------
            // Step 7: Register Autofac as the DI container factory
            //         (migrated from App_Start/DependencyInjectionSetup.cs)
            // -----------------------------------------------------------------------
            builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
            builder.Host.ConfigureContainer<ContainerBuilder>(ConfigureContainer);

            // -----------------------------------------------------------------------
            // Step 8: Build the application
            // -----------------------------------------------------------------------
            var app = builder.Build();

            // -----------------------------------------------------------------------
            // Step 9: Configure the HTTP request pipeline
            // -----------------------------------------------------------------------
            if (app.Environment.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else
            {
                app.UseExceptionHandler("/Home/Error");
                // Default HSTS value is 30 days.
                // See https://aka.ms/aspnetcore-hsts for production guidance.
                app.UseHsts();
            }

            app.UseHttpsRedirection();
            app.UseStaticFiles();

            app.UseRouting();

            app.UseAuthentication();

            // For local dev, inject a pre-authenticated identity via middleware
            // (migrated from AuthenticationSetup.ConfigureLocalAuthentication)
            if (!isAwsAuth)
            {
                app.UseMiddleware<LocalAuthenticationMiddleware>();
            }

            app.UseAuthorization();

            // -----------------------------------------------------------------------
            // Step 10: Map routes
            //          (migrated from App_Start/RouteConfig.cs + AdminAreaRegistration)
            // -----------------------------------------------------------------------
            app.MapAreaControllerRoute(
                name: "Admin_default",
                areaName: "Admin",
                pattern: "Admin/{controller}/{action}/{id?}",
                defaults: new { action = "Index" });

            app.MapControllerRoute(
                name: "default",
                pattern: "{controller=Home}/{action=Index}/{id?}");

            app.Run();
        }

        // ---------------------------------------------------------------------------
        // Autofac container configuration
        // (migrated from App_Start/DependencyInjectionSetup.cs)
        // ---------------------------------------------------------------------------
        private static void ConfigureContainer(ContainerBuilder containerBuilder)
        {
            // --- Domain / Application Services ---
            containerBuilder.RegisterType<BookService>().As<IBookService>();
            containerBuilder.RegisterType<OrderService>().As<IOrderService>();
            containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
            containerBuilder.RegisterType<OfferService>().As<IOfferService>();
            containerBuilder.RegisterType<CustomerService>().As<ICustomerService>();
            containerBuilder.RegisterType<AddressService>().As<IAddressService>();
            containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
            containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>();

            // --- Database Context ---
            var connectionString = BookstoreConfiguration.GetConnectionString("BookstoreDatabaseConnection");
            containerBuilder.RegisterType<ApplicationDbContext>()
                .WithParameter("connectionString", connectionString)
                .InstancePerLifetimeScope();

            // --- Repositories ---
            containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>();
            containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>();
            containerBuilder.RegisterType<BookRepository>().As<IBookRepository>();
            containerBuilder.RegisterType<OfferRepository>().As<IOfferRepository>();
            containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
            containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>();
            containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

            // --- Paginated list ---
            containerBuilder.RegisterGeneric(typeof(PaginatedList<>))
                .As(typeof(IPaginatedList<>))
                .InstancePerLifetimeScope();

            // --- File Service ---
            if (BookstoreConfiguration.GetSetting("Services/FileService") == "aws")
            {
                containerBuilder.RegisterType<AmazonS3Client>().As<IAmazonS3>();
                containerBuilder.RegisterType<S3FileService>().As<IFileService>();
            }
            else
            {
                // Resolve the web-root path for local file storage
                var webRootPath = System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(
                        System.Reflection.Assembly.GetExecutingAssembly().Location)!,
                    "wwwroot",
                    "Content");

                containerBuilder.RegisterInstance(new LocalFileService(webRootPath)).As<IFileService>();
            }

            // --- Image Validation Service ---
            if (BookstoreConfiguration.GetSetting("Services/ImageValidationService") == "aws")
            {
                containerBuilder.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>();
                containerBuilder.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
            }
            else
            {
                containerBuilder.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
            }

            // --- Local Authentication Middleware (only needed for non-AWS auth) ---
            if (BookstoreConfiguration.GetSetting("Services/Authentication") != "aws")
            {
                containerBuilder.RegisterType<LocalAuthenticationMiddleware>();
            }
        }
    }
}
