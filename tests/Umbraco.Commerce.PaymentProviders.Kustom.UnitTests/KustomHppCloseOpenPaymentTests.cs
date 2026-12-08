using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Flurl.Http;
using Flurl.Http.Testing;
using Umbraco.Commerce.Common;
using Umbraco.Commerce.Common.Logging;
using Umbraco.Commerce.Core.Api;
using Umbraco.Commerce.Core.Models;
using Umbraco.Commerce.Core.PaymentProviders;
using Umbraco.Commerce.Core.Services;
using Umbraco.Commerce.PaymentProviders.Kustom.Api;
using Umbraco.Commerce.PaymentProviders.Kustom.Api.Models;

namespace Umbraco.Commerce.PaymentProviders.Kustom.UnitTests
{
    // Makes sure no spec in this project can reach a real host. HttpTest answers the specs that use it;
    // any Flurl client created outside HttpTest gets this handler, which never forwards the request.
    internal static class NoNetworkGuard
    {
#pragma warning disable CA2255 // ModuleInitializer is the only way to install the guard before any spec runs
        [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
        internal static void Install() => FlurlHttp.Clients.WithDefaults(b => b.AddMiddleware(() => new Handler()));

        private sealed class Handler : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException($"A spec tried to call {request.RequestUri} outside Flurl's HttpTest");
            }
        }
    }

    // Feature: Disable the old Kustom HPP session when a started payment is reset or checkout restarts.
    // Requests are intercepted by Flurl's HttpTest, so nothing leaves the process.
    public sealed class KustomHppCloseOpenPaymentTests : IDisposable
    {
        private const string OldSessionId = "hpp_old";
        private const string OrderNumber = "ORDER-1";
        private const string DisableUrl = KustomClient.EuPlaygroundApiUrl + "/hpp/v1/sessions/" + OldSessionId;

        private static readonly string SettingsAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-user:test-pass"));

        private readonly HttpTest _http = new();
        private readonly ILogger<KustomHppPaymentProvider> _loggerProxy = DispatchProxy.Create<ILogger<KustomHppPaymentProvider>, CapturingLogger>();

        private CapturingLogger _logger => (CapturingLogger)(object)_loggerProxy;

        public void Dispose()
        {
            _http.Dispose();
            GC.SuppressFinalize(this);
        }

        // Scenario: a started payment is reset
        [Fact]
        public async Task Given_An_Old_Session_When_Closing_Then_Kustom_Is_Asked_To_Disable_That_Session()
        {
            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(OldSessionId));

            // asserts
            _http.ShouldHaveCalled(DisableUrl).WithVerb(HttpMethod.Delete).Times(1);
            _http.CallLog.Should().ContainSingle();
        }

        [Fact]
        public async Task Given_An_Old_Session_When_Closing_Then_The_Request_Uses_The_Credentials_And_Region_From_Settings()
        {
            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(OldSessionId));

            // asserts
            _http.ShouldHaveCalled(DisableUrl).WithHeader("Authorization", SettingsAuth);
        }

        [Fact]
        public async Task Given_Live_Settings_When_Closing_Then_The_Live_Url_And_Live_Credentials_Are_Used()
        {
            // preparation
            var settings = NewSettings();
            settings.TestMode = false;
            settings.LiveApiUsername = "live-user";
            settings.LiveApiPassword = "live-pass";

            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(OldSessionId, settings));

            // asserts
            var liveAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("live-user:live-pass"));
            _http.ShouldHaveCalled(KustomClient.EuLiveApiUrl + "/hpp/v1/sessions/" + OldSessionId).WithHeader("Authorization", liveAuth);
        }

        [Fact]
        public async Task Given_A_Cancelled_Token_When_Closing_Then_The_Token_Reaches_The_Kustom_Call()
        {
            // preparation
            // Flurl's HttpTest ignores tokens, so step out of it: a real HttpClient given an already
            // cancelled token throws before any I/O. Without the token the call would go to the network instead.
            _http.Dispose();
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            // execution
            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldSessionId), cts.Token);

            // asserts
            (await act.Should().ThrowAsync<KustomApiException>())
                .Where(e => HasInner<OperationCanceledException>(e));
        }

        // The session id is stored on the order, so it is treated as a single path segment, whatever it contains.
        [Theory]
        [InlineData("a/b")]
        [InlineData("../x")]
        [InlineData("x?y=z")]
        [InlineData("x#y")]
        public async Task Given_A_Session_Id_With_Special_Characters_When_Closing_Then_The_Request_Stays_Under_The_Sessions_Path(string sessionId)
        {
            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(sessionId));

            // asserts
            Flurl.Http.FlurlCall call = _http.CallLog.Should().ContainSingle().Subject;
            call.Request.Verb.Should().Be(HttpMethod.Delete);
            call.HttpRequestMessage.RequestUri!.AbsolutePath.Should().StartWith("/hpp/v1/sessions/").And.NotBe("/hpp/v1/sessions/");
            call.HttpRequestMessage.RequestUri.AbsolutePath["/hpp/v1/sessions/".Length..].Should().NotContain("/");
            call.HttpRequestMessage.RequestUri.Query.Should().BeEmpty();
            call.HttpRequestMessage.RequestUri.Host.Should().Be(new Uri(KustomClient.EuPlaygroundApiUrl).Host);
        }

        [Theory]
        [InlineData(".")]
        [InlineData("..")]
        public async Task Given_A_Dot_Segment_As_Session_Id_When_Closing_Then_No_Http_Call_Is_Made(string sessionId)
        {
            // execution
            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(sessionId));

            // asserts
            await act.Should().ThrowAsync<ArgumentException>();
            _http.CallLog.Should().BeEmpty();
        }

        [Fact]
        public async Task Given_No_Session_Id_When_Closing_Then_No_Http_Call_Is_Made()
        {
            // execution
            await NewProvider().CloseOpenPaymentAsync(NewContext(null));

            // asserts
            _http.CallLog.Should().BeEmpty();
        }

        // Scenario: checkout restarts
        [Fact]
        public async Task Given_An_Old_Session_When_A_New_Form_Is_Built_Then_The_Old_Session_Is_Disabled_Before_The_New_One_Is_Created()
        {
            // preparation
            QueueSuccessfulFormResponses(disableStatus: 204);

            // execution
            await NewProvider().GenerateFormAsync(NewContext(OldSessionId));

            // asserts
            _http.CallLog.Select(c => $"{c.Request.Verb} {c.Request.Url.Path}").Should().Equal(
                $"DELETE /hpp/v1/sessions/{OldSessionId}",
                "POST /checkout/v3/orders",
                "POST /hpp/v1/sessions");
        }

        [Fact]
        public async Task Given_An_Old_Session_When_A_New_Form_Is_Built_Then_The_Disable_Request_Uses_The_Settings_Credentials()
        {
            // preparation
            QueueSuccessfulFormResponses(disableStatus: 204);

            // execution
            await NewProvider().GenerateFormAsync(NewContext(OldSessionId));

            // asserts
            _http.ShouldHaveCalled(DisableUrl).WithHeader("Authorization", SettingsAuth);
        }

        [Fact]
        public async Task Given_No_Old_Session_When_A_New_Form_Is_Built_Then_Nothing_Is_Disabled()
        {
            // preparation
            QueueSuccessfulFormResponses(disableStatus: null);

            // execution
            await NewProvider().GenerateFormAsync(NewContext(null));

            // asserts
            _http.CallLog.Should().NotContain(c => c.Request.Verb == HttpMethod.Delete);
        }

        [Fact]
        public async Task Given_The_Caller_Token_Is_Cancelled_When_A_New_Form_Is_Built_Then_The_Cancellation_Propagates()
        {
            // preparation
            _http.SimulateException(new TaskCanceledException("cancelled"));
            QueueSuccessfulFormResponses(disableStatus: null);
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            // execution
            Func<Task> act = () => NewProvider().GenerateFormAsync(NewContext(OldSessionId), cts.Token);

            // asserts
            // KustomClient wraps the cancelled call in KustomApiException, so the cancellation is the root cause.
            (await act.Should().ThrowAsync<KustomApiException>()).Which.GetBaseException().Should().BeAssignableTo<OperationCanceledException>();
            _logger.Entries.Should().NotContain(e => e.Method == "Warn");
            _http.CallLog.Should().NotContain(c => c.Request.Verb == HttpMethod.Post);
        }

        // Scenario: Kustom refuses to disable the old session
        [Fact]
        public async Task Given_A_Failed_Disable_When_A_New_Form_Is_Built_Then_A_New_Form_Is_Returned()
        {
            // preparation
            QueueSuccessfulFormResponses(disableStatus: 500);

            // execution
            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldSessionId));

            // asserts
            result.Form.Action.Should().Be("https://pay.kustom.test/new");
            result.MetaData["kustomSessionId"].Should().Be("hpp_new");
        }

        [Fact]
        public async Task Given_A_Failed_Disable_When_A_New_Form_Is_Built_Then_A_Warning_Names_The_Order_And_Not_The_Session()
        {
            // preparation
            QueueSuccessfulFormResponses(disableStatus: 500);

            // execution
            await NewProvider().GenerateFormAsync(NewContext(OldSessionId));

            // asserts
            _logger.Entries.Should().ContainSingle(e => e.Method == "Warn" && e.Args.Contains(OrderNumber));
            AssertSessionIdOnlyLoggedAtDebug();
            _logger.Entries.Should().Contain(e => e.Method == "Debug" && e.Args.Contains(OldSessionId));
        }

        // Scenario: the old session is already gone (Kustom answers 400 for a completed session and 404 for an expired or unknown one)
        [Theory]
        [InlineData(400)]
        [InlineData(404)]
        public async Task Given_A_Session_Kustom_No_Longer_Has_When_Closing_Then_It_Does_Not_Throw_And_Logs_Information(int status)
        {
            // preparation
            _http.RespondWith(string.Empty, status);

            // execution
            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldSessionId));

            // asserts
            await act.Should().NotThrowAsync();
            _logger.Entries.Should().ContainSingle(e => e.Method == "Info" && e.Args.Contains(OrderNumber));
            AssertSessionIdOnlyLoggedAtDebug();
            _logger.Entries.Should().Contain(e => e.Method == "Debug" && e.Args.Contains(OldSessionId));
        }

        [Fact]
        public async Task Given_A_Server_Error_When_Closing_Then_The_Failure_Reaches_The_Caller()
        {
            // preparation
            _http.RespondWith(string.Empty, 500);

            // execution
            Func<Task> act = () => NewProvider().CloseOpenPaymentAsync(NewContext(OldSessionId));

            // asserts
            await act.Should().ThrowAsync<KustomApiException>();
        }

        [Theory]
        [InlineData(400)]
        [InlineData(404)]
        public async Task Given_A_Session_Kustom_No_Longer_Has_When_A_New_Form_Is_Built_Then_A_Form_Is_Returned_Without_A_Warning(int status)
        {
            // preparation
            QueueSuccessfulFormResponses(disableStatus: status);

            // execution
            PaymentFormResult result = await NewProvider().GenerateFormAsync(NewContext(OldSessionId));

            // asserts
            result.Form.Action.Should().Be("https://pay.kustom.test/new");
            _logger.Entries.Should().NotContain(e => e.Method == "Warn");
            _logger.Entries.Should().ContainSingle(e => e.Method == "Info" && e.Args.Contains(OrderNumber));
            AssertSessionIdOnlyLoggedAtDebug();
            _logger.Entries.Should().Contain(e => e.Method == "Debug" && e.Args.Contains(OldSessionId));
        }

        private static bool HasInner<T>(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is T)
                {
                    return true;
                }
            }

            return false;
        }

        private void QueueSuccessfulFormResponses(int? disableStatus)
        {
            if (disableStatus.HasValue)
            {
                _http.RespondWith(string.Empty, disableStatus.Value);
            }

            _http.RespondWith("""{"order_id":"c1","status":"checkout_incomplete"}""");
            _http.RespondWith("""{"session_id":"hpp_new","redirect_url":"https://pay.kustom.test/new"}""");
        }

        private KustomHppPaymentProvider NewProvider()
            => new(CreateCommerceContext(), _loggerProxy);

        private static KustomHppSettings NewSettings() => new()
        {
            TestMode = true,
            TestApiUsername = "test-user",
            TestApiPassword = "test-pass",
            ContinueUrl = "https://shop.test/continue",
            CancelUrl = "https://shop.test/cancel",
            ErrorUrl = "https://shop.test/error",
            ApiRegion = KustomApiRegion.Europe,
        };

        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static T Create<T>(params object?[] args) => (T)Activator.CreateInstance(typeof(T), Flags, null, args, null)!;

        private static void Set(object target, string property, object? value)
            => target.GetType().GetProperty(property, Flags)!.SetValue(target, value);

        // Core's order and context types have internal constructors, so build them by reflection.
        private static PaymentProviderContext<KustomHppSettings> NewContext(string? sessionId, KustomHppSettings? settings = null)
        {
            var state = Create<OrderState>(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true);
            Set(state, nameof(OrderState.OrderNumber), OrderNumber);
            Set(state, nameof(OrderState.PaymentCountryId), CountryId);
            Set(state, nameof(OrderState.PaymentMethodId), Guid.NewGuid());
            Set(state, nameof(OrderState.TransactionAmount), ReadOnlyOrderTransactionAmount.ZeroValue(state.CurrencyId));
            if (sessionId != null)
            {
                state.Properties.Add("kustomSessionId", new PropertyValue(sessionId));
            }

            var order = Create<OrderReadOnly>(state);
            var urls = Create<PaymentProviderUrlsContext>("https://shop.test/continue", "https://shop.test/cancel", "https://shop.test/error", "https://shop.test/callback");
            var baseCtx = Create<PaymentProviderContext>(order, new Dictionary<string, string>(), urls);

            return Create<PaymentProviderContext<KustomHppSettings>>(baseCtx, settings ?? NewSettings());
        }

        private static readonly Guid CountryId = Guid.NewGuid();

        private static UmbracoCommerceContext CreateCommerceContext()
        {
            var factory = DispatchProxy.Create<IFactory, FakeFactory>();
            var services = new UmbracoCommerceServiceContext(factory);
            return new UmbracoCommerceContext(new Lazy<UmbracoCommerceServiceContext>(services), null!, null!, null!, null!, null!, null!);
        }

        // Answers the few Core service calls GenerateFormAsync makes before it talks to Kustom.
        private class FakeFactory : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                // GetInstance<Lazy<TService>>() -> a Lazy that builds a fake TService on demand.
                Type lazyType = targetMethod!.GetGenericArguments()[0];
                Type serviceType = lazyType.GetGenericArguments()[0];
                object service = typeof(DispatchProxy).GetMethods()
                    .First(m => m.Name == nameof(Create) && m.GetGenericArguments().Length == 2)
                    .MakeGenericMethod(serviceType, typeof(FakeService))
                    .Invoke(null, null)!;
                Delegate factory = Expression.Lambda(typeof(Func<>).MakeGenericType(serviceType), Expression.Constant(service, serviceType)).Compile();
                return Activator.CreateInstance(lazyType, factory);
            }
        }

        private class FakeService : DispatchProxy
        {
            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                object? result = targetMethod!.Name switch
                {
                    "GetIso3166CountryRegionsAsync" => new List<Iso3166Country> { new() { Code = "SE", Name = "Sweden" } }.AsEnumerable(),
                    "GetCountryAsync" => Country(),
                    "GetCurrencyAsync" => Currency(),
                    _ => throw new NotSupportedException(targetMethod.Name),
                };

                Type taskResult = targetMethod.ReturnType.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(taskResult).Invoke(null, [result]);
            }

            private static CountryReadOnly Country()
            {
                var state = Create<CountryState>(Guid.NewGuid());
                Set(state, nameof(CountryState.Code), "se");
                Set(state, nameof(CountryState.Name), "Sweden");
                return Create<CountryReadOnly>(state);
            }

            private static CurrencyReadOnly Currency()
            {
                var state = Create<CurrencyState>(Guid.NewGuid());
                Set(state, nameof(CurrencyState.Code), "sek");
                Set(state, nameof(CurrencyState.Name), "Swedish krona");
                return Create<CurrencyReadOnly>(state);
            }
        }

        // Arguments are compared by equality elsewhere, so check their text here, which covers exceptions and their inner exceptions.
        private void AssertSessionIdOnlyLoggedAtDebug()
        {
            IEnumerable<string> aboveDebug = _logger.Entries
                .Where(e => e.Method != "Debug")
                .SelectMany(e => e.Args)
                .Select(a => a?.ToString() ?? string.Empty);

            aboveDebug.Should().NotContain(text => text.Contains(OldSessionId));
        }

        private class CapturingLogger : DispatchProxy
        {
            public List<(string Method, object?[] Args)> Entries { get; } = [];

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                if (targetMethod!.Name != "IsEnabled")
                {
                    Entries.Add((targetMethod.Name, Flatten(args)));
                }

                return targetMethod.ReturnType == typeof(bool) ? true : null;
            }

            private static object?[] Flatten(object?[]? args)
                => (args ?? []).SelectMany(a => a is object?[] arr ? arr : [a]).ToArray();
        }
    }
}
