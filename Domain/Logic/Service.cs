using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Amazon.S3.Model.Internal.MarshallTransformations;
using Newtonsoft.Json;
using Olive;
using Olive.Entities;
using Olive.Entities.Data;
using Olive.Microservices.Hub.Utilities.UrlExtensions;
using Polly.Caching;

namespace Olive.Microservices.Hub
{
    public partial class Service
    {
        public static IEnumerable<Service> All { get; internal set; }

        /// <summary>Guards the board and search source collections, which the services fill in concurrently.</summary>
        static readonly object SourcesLock = new();
        public string FeaturesJsonPath() => $"/features/services/{Name}.json";
        public string GetBoardSourceUrl() => GetAbsoluteImplementationUrl("olive/board/features/");
        public string GetGlobalSearchUrl()
        {
            if (UseIframe)
                // return GetAbsoluteImplementationUrl("global-search.axd") + "#" + Icon;
                return null;

            return GetAbsoluteImplementationUrl("api/global-search") + "#" + Icon;
        }

        public static object GetAllForJsVariables()
        {
            return All
                .Select(x => new { x.BaseUrl, x.Name })
                .ToList();
        }

        protected override async Task OnValidating(EventArgs e)
        {
            await base.OnValidating(e);

            if (!BaseUrl.ToLower().StartsWith("http")) BaseUrl = BaseUrl.WithPrefix("http://");
        }

        public override async Task Validate()
        {
            await base.Validate();

            if (Name.UrlEncode() != Name)
                throw new ValidationException("Name is not in the correct format: " + Name.UrlEncode());
        }

        string GetHubImplementationUrlPrefix() => Name.ToLower().WithWrappers("[", "]");

        public string GetHubImplementationUrl(string relativeUrl)
            => GetHubImplementationUrlPrefix().AppendUrlPath(relativeUrl);

        public string GetAbsoluteImplementationUrl(string relativeUrl, bool withApi = false) => (withApi ? GetServiceBaseUrlWithApi(BaseUrl, HasApiBackend) : BaseUrl).AppendUrlPath(relativeUrl);
        public static Service GetServiceFromURL(string relativeUrl)
        {
            Service hub = null;
            foreach (var service in All)
            {
                if (service.Name.ToLower() != "hub" && relativeUrl.StartsWith(service.BaseUrl))
                    return service;
                else if (service.Name.ToLower() == "hub" && relativeUrl.StartsWith(service.BaseUrl))
                    hub = service;
            }
            return hub;
        }
        public static Service FindByName(string name)
        {
            var result = All.FirstOrDefault(s => s.Name == name);
            if (result == null) return new Service();
            return result;
        }

        public class DataProvider : LimitedDataProvider
        {
            public static void Register()
            {
                var config = Context.Current.GetService<IDatabaseProviderConfig>();
                config.RegisterDataProvider(typeof(Service), new DataProvider());
            }

            public override Task<IEntity> Get(object objectID)
            {
                var id = objectID.ToString().To<Guid>();
                return Task.FromResult((IEntity)All.First(x => x.ID == id));
            }
        }

        string GetServiceBaseUrlWithApi(string baseUrl, bool hasApiBackend)
        {
            if (!hasApiBackend) return baseUrl;
            var domain = Config.Get("Authentication:Cookie:Domain").Trim('/');
            baseUrl = baseUrl.Replace("." + domain, "api." + domain);
            return baseUrl;
        }

        public async Task GetAndSaveFeaturesJson()
        {
            // Trailing slash matches board feature URLs; some services (e.g. Training) 301 the no-slash URL and leave S3 stale if the redirect fails.
            var url = GetAbsoluteImplementationUrl("olive/features/", withApi: false).AsUri();

            try
            {
                var runtimeFeatures = JsonConvert.DeserializeObject<Mvc.Microservices.Feature[]>(await url.Download(timeOutSeconds: 10));
                await Features.Repository.Write(FeaturesJsonPath(), JsonConvert.SerializeObject(runtimeFeatures));
            }
            catch (Exception ex)
            {
                Log.For(typeof(Service)).Error(
                    ex,
                    $"Failed to refresh features for {Name} from {url}. Write path: {FeaturesJsonPath()}, BaseUrl: {BaseUrl}, HasApiBackend: {HasApiBackend}. Existing S3 snapshot is unchanged.");
            }
        }

        public async Task GetBoardComponentSources()
        {
            var url = GetAbsoluteImplementationUrl("olive/board/sources").AsUri();

            try
            {
                var sources = JsonConvert.DeserializeObject<string[]>(await url.Download(timeOutSeconds: 10));
                if (sources != null)
                lock (SourcesLock)
                {
                    foreach (var source in sources.Select(x => x.ToLower()))
                    {
                        if (BoardSources.BoardComponentSources.ContainsKey(source))
                            BoardSources.BoardComponentSources[source].Add(GetBoardSourceUrl());
                        else BoardSources.BoardComponentSources.Add(source, new List<string> { GetBoardSourceUrl() });
                    }
                }
            }
            catch (Exception ex)
            {
                Log.For(typeof(Service)).Warning(ex, url + " failed. Board sources of " + Name + " are left out.");
            }
        }

        public async Task GetGlobalSearchSources()
        {
            var url = GetAbsoluteImplementationUrl("/api/global-search?searcher=s");
            if (UseIframe)
                url = GetAbsoluteImplementationUrl("/global-search.axd?searcher=s");

            try
            {
                var respone = await url.AsUri().Download(timeOutSeconds: 10);
                lock (SourcesLock) SearchSources.Urls.Add(GetGlobalSearchUrl());
            }
            catch (Exception ex) when (IsNotFound(ex))
            {
                // The service has no search source: most search through the GlobalSearch service instead, and
                // answer this anonymous probe with 404. Left out as before, but it is not a failure to log on
                // every refresh. Anything else (a timeout, a 500) still is.
            }
            catch (Exception ex)
            {
                Log.For(typeof(Service)).Warning(ex, url + " failed. Search sources of " + Name + " are left out.");
            }
        }

        static bool IsNotFound(Exception ex)
        {
            for (; ex != null; ex = ex.InnerException)
                if (ex is System.Net.WebException { Response: System.Net.HttpWebResponse { StatusCode: System.Net.HttpStatusCode.NotFound } })
                    return true;

            return false;
        }
    }
}