using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using JsonConvert = Newtonsoft.Json.JsonConvert;   

[assembly: InternalsVisibleTo("Modio.UnityClient")]

namespace Modio.API
{
    public class ModioAPIRequestOptions : IDisposable
    {
        internal Dictionary<string, string> QueryParameters { get; } = new Dictionary<string, string>();
        internal Dictionary<string, string> HeaderParameters { get; } = new Dictionary<string, string>();
        internal bool RequiresAuthentication { get; private set; }
        /// <summary>The request body and its successful response hold credentials or personal data, ie; platform
        /// tokens, security codes, email addresses, or the access and refresh tokens returned. The response is not
        /// logged, and the request is logged by <see cref="DescribeCredentialBody"/>.</summary>
        internal bool ContainsCredentials { get; private set; }

        internal const string CREDENTIALS_OMITTED = "(body omitted: contains credentials)";

        // Form fields of credential requests that are safe to log, as they help debug a failed login. Any other
        // field's value is omitted, so a credential field added later is never logged by mistake.
        static readonly HashSet<string> LoggableCredentialFormFields = new HashSet<string>
        {
            "date_expires",
            "device",
            "display_name_portal",
            "env",
            "grant_type",
            "monetization_account",
            "terms_agreed",
        };

        internal Dictionary<string, string> FormParameters { get; } = new Dictionary<string, string>();

        internal Dictionary<string, ModioAPIFileParameter> FileParameters { get; } =
            new Dictionary<string, ModioAPIFileParameter>();

        public byte[] BodyDataBytes { get; private set; }
        
        ModioAPIRequestContentType _contentType;

        internal void SetContentType(ModioAPIRequestContentType contentType)
        {
            _contentType = contentType;
        }

        public void Dispose()
        {
            RequiresAuthentication = false;
            ContainsCredentials = false;
            HeaderParameters.Clear();
            QueryParameters.Clear();
            FormParameters.Clear();
            FileParameters.Clear();
        }

        internal void AddQueryParameter(string key, object value)
        {
            if (value != null) QueryParameters.Add(key, ParameterToString(value));
        }

        internal void AddHeaderParameter(string key, object value)
        {
            if (value != null) HeaderParameters.Add(key, ParameterToString(value));
        }

        internal void AddFilterParameters(SearchFilter filter)
        {
            if (filter == null) return;

            AddQueryParameter("_offset", filter.PageIndex * filter.PageSize);
            AddQueryParameter("_limit", filter.PageSize);

            foreach (KeyValuePair<string, object> parameter in filter.Parameters)
                AddQueryParameter(parameter.Key, parameter.Value);
        }

        public void RequireAuthentication() => RequiresAuthentication = true;

        internal void MarkContainsCredentials() => ContainsCredentials = true;

        /// <summary>Describes a credential request's body for logging. Lists every form field, but shows only the
        /// length of values not known to be safe, which still shows an empty or truncated token.</summary>
        internal string DescribeCredentialBody()
        {
            if (FormParameters.Count == 0) return CREDENTIALS_OMITTED;

            var builder = new StringBuilder();

            foreach ((string key, string value) in FormParameters)
            {
                builder.AppendLine(
                    LoggableCredentialFormFields.Contains(key)
                        ? $"{key}: {value}"
                        : $"{key}: (omitted, {value?.Length ?? 0} chars)"
                );
            }

            return builder.ToString();
        }

        static string ParameterToString(object value)
        {
            switch (value)
            {
                case null:
                    return string.Empty;
                
                case IEnumerable<string> e:
                    return string.Join(",", e);
                
                case ICollection collection:
                {
                    var stringBuilder = new StringBuilder();

                    var index = 0;

                    foreach (object o in collection)
                    {
                        if (index++ > 0) stringBuilder.Append(",");
                        stringBuilder.Append(o);
                    }

                    return stringBuilder.ToString();
                }
                
                case bool:
                    return $"{value}".ToLowerInvariant();
                
                default:
                    return $"{value}";
            }
        }

        public void AddBody(byte[] data)
        {
            BodyDataBytes = data;
        }

        public void AddBody(IApiRequest request)
        {
            foreach (KeyValuePair<string, object> bodyParam in request.GetBodyParameters())
            {
                if (bodyParam.Value is ModioAPIFileParameter file)
                    FileParameters.Add(bodyParam.Key, file);
                else if (bodyParam.Value != null)
                {
                    if (_contentType is ModioAPIRequestContentType.MultipartFormData 
                                        or ModioAPIRequestContentType.FormUrlEncoded
                        && bodyParam.Value is IEnumerable enumerable and not string)
                    {
                        var index = 0;
                        foreach (object o in enumerable)
                            FormParameters.Add($"{bodyParam.Key}[{index++}]", o.ToString());
                        if(index == 0)
                            FormParameters.Add($"{bodyParam.Key}[]", string.Empty);

                        continue;
                    }
                    
                    FormParameters.Add(bodyParam.Key, ParameterToString(bodyParam.Value));
                }
            }
        }

        public void AddBody(IApiRequest request, string hint)
        {
            switch (hint)
            {
                case "application/json":
                    var nonNull = request.GetBodyParameters().Where(param => param.Value != null);
                    string body = JsonConvert.SerializeObject(nonNull);
                    AddBody(Encoding.UTF8.GetBytes(body));
                    break;

                default:
                    AddBody(request);
                    break;
            }
        }
    }
}
