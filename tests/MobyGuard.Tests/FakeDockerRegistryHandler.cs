using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MobyGuard.Tests;

public class FakeDockerRegistryHandler : HttpMessageHandler
{
    public const string DemoDigest = "sha256:46faa9a1ae6813194b53921a370f2f4f8c5e1aae228a89bceafef5847a6a3278";
    public const string ConfigDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    public const string LayerDigest = "sha256:2222222222222222222222222222222222222222222222222222222222222222";
    public const string MultiArchIndexDigest = "sha256:3333333333333333333333333333333333333333333333333333333333333333";
    public const string MultiArchArm64Digest = "sha256:4444444444444444444444444444444444444444444444444444444444444444";
    public const string Arm64ConfigDigest = "sha256:5555555555555555555555555555555555555555555555555555555555555555";
    public const string Arm64LayerDigest = "sha256:6666666666666666666666666666666666666666666666666666666666666666";
    public const string AttestationDigest = "sha256:7777777777777777777777777777777777777777777777777777777777777777";

    private readonly object _lock = new();
    private HashSet<string> _repositories = new(StringComparer.OrdinalIgnoreCase) { "team-a/demo-app", "team-b/secret-app" };
    private HashSet<string> _demoTags = new(StringComparer.Ordinal) { "v1.0.0" };
    private Dictionary<string, (string Digest, string ConfigDigest, string CreatedIso)> _customDemoTagMeta = new(StringComparer.Ordinal);

    private readonly Dictionary<string, (string Digest, string MediaType, string Body)> _rawDemoManifests = new(StringComparer.Ordinal);

    private readonly Dictionary<string, string> _rawResponses = new(StringComparer.Ordinal);

    private readonly List<(HttpMethod? Method, Func<string, bool> PathMatches)> _faults = [];

    /// <summary>How long every registry request takes to answer, to stand in for a slow registry.</summary>
    public TimeSpan ResponseDelay { get; set; } = TimeSpan.Zero;

    public int CatalogRequestCount { get; private set; }
    public List<string> RequestLog { get; } = [];
    public int TagsRequestCount { get; private set; }
    public List<string> CapturedTokenSubjects { get; } = [];

    public void Reset()
    {
        lock (_lock)
        {
            _repositories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "team-a/demo-app", "team-b/secret-app" };
            _demoTags = new HashSet<string>(StringComparer.Ordinal) { "v1.0.0" };
            _customDemoTagMeta = new Dictionary<string, (string Digest, string ConfigDigest, string CreatedIso)>(StringComparer.Ordinal);
            CatalogRequestCount = 0;
            TagsRequestCount = 0;
            CapturedTokenSubjects.Clear();
            RequestLog.Clear();
            _faults.Clear();
            _rawDemoManifests.Clear();
            _rawResponses.Clear();
            ResponseDelay = TimeSpan.Zero;
        }
    }

    /// <summary>Makes matching requests fail with 503, as a flaky or overloaded registry would.</summary>
    public void FailRequests(Func<string, bool> pathMatches, HttpMethod? method = null)
    {
        lock (_lock)
        {
            _faults.Add((method, pathMatches));
        }
    }

    public void ClearFaults()
    {
        lock (_lock)
        {
            _faults.Clear();
        }
    }

    public string GetConfigDigest(string tag)
    {
        lock (_lock)
        {
            return _customDemoTagMeta[tag].ConfigDigest;
        }
    }

    public void AddRepository(string repoName)
    {
        lock (_lock)
        {
            _repositories.Add(repoName);
        }
    }

    public void AddDemoTag(string tag)
    {
        lock (_lock)
        {
            _demoTags.Add(tag);
        }
    }

    public void SetDemoTagManifest(string tag, string digest, string createdIso)
    {
        lock (_lock)
        {
            _demoTags.Add(tag);
            var cfgDigest = $"sha256:cfg-{tag.GetHashCode():x8}";
            _customDemoTagMeta[tag] = (digest, cfgDigest, createdIso);
        }
    }

    /// <summary>Serves this exact manifest for a digest of team-a/demo-app and, when given, for a tag.</summary>
    public void SetRawDemoManifest(string digest, string mediaType, string body, string? tag = null)
    {
        lock (_lock)
        {
            _rawDemoManifests[digest] = (digest, mediaType, body);
            if (tag is not null)
            {
                _demoTags.Add(tag);
                _rawDemoManifests[tag] = (digest, mediaType, body);
            }
        }
    }

    /// <summary>Answers GET requests for this path with exactly this content.</summary>
    public void SetRawResponse(string path, string body)
    {
        lock (_lock)
        {
            _rawResponses[path] = body;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (ResponseDelay > TimeSpan.Zero)
        {
            await Task.Delay(ResponseDelay, cancellationToken);
        }

        return await SendCoreAsync(request);
    }

    private Task<HttpResponseMessage> SendCoreAsync(HttpRequestMessage request)
    {
        RecordTokenSubject(request.Headers.Authorization);

        var path = Uri.UnescapeDataString(request.RequestUri?.AbsolutePath ?? string.Empty);

        lock (_lock)
        {
            RequestLog.Add($"{request.Method} {path}");
            if (_faults.Any(f => (f.Method is null || f.Method == request.Method) && f.PathMatches(path)))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            const string manifestsPath = "/v2/team-a/demo-app/manifests/";
            if ((request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
                && path.StartsWith(manifestsPath, StringComparison.Ordinal)
                && _rawDemoManifests.TryGetValue(path[manifestsPath.Length..], out var raw))
            {
                var rawResponse = JsonResponse(HttpStatusCode.OK, raw.Body, raw.MediaType);
                rawResponse.Headers.TryAddWithoutValidation("Docker-Content-Digest", raw.Digest);
                return Task.FromResult(rawResponse);
            }

            if (request.Method == HttpMethod.Get && _rawResponses.TryGetValue(path, out var body))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, body));
            }
        }

        if (request.Method == HttpMethod.Get && path == "/v2/_catalog")
        {
            string[] repos;
            lock (_lock)
            {
                CatalogRequestCount++;
                repos = _repositories.ToArray();
            }

            var reposJson = string.Join(",", repos.Select(r => $"\"{r}\""));
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "repositories": [{{reposJson}}]
                }
                """));
        }

        if (request.Method == HttpMethod.Get && path == "/v2/team-a/demo-app/tags/list")
        {
            string[] tags;
            lock (_lock)
            {
                TagsRequestCount++;
                tags = _demoTags.ToArray();
            }

            var tagsJson = string.Join(",", tags.Select(t => $"\"{t}\""));
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "name": "team-a/demo-app",
                  "tags": [{{tagsJson}}]
                }
                """));
        }

        if ((request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
            && (path == "/v2/team-a/demo-app/manifests/v1.0.0" || path == $"/v2/team-a/demo-app/manifests/{DemoDigest}"))
        {
            bool exists;
            lock (_lock)
            {
                exists = _demoTags.Contains("v1.0.0");
            }

            if (!exists)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var response = JsonResponse(
                HttpStatusCode.OK,
                $$"""
                {
                  "schemaVersion": 2,
                  "mediaType": "application/vnd.docker.distribution.manifest.v2+json",
                  "config": {
                    "mediaType": "application/vnd.docker.container.image.v1+json",
                    "size": 1024,
                    "digest": "{{ConfigDigest}}"
                  },
                  "layers": [
                    {
                      "mediaType": "application/vnd.docker.image.rootfs.diff.tar.gzip",
                      "size": 4096,
                      "digest": "{{LayerDigest}}"
                    }
                  ]
                }
                """,
                "application/vnd.docker.distribution.manifest.v2+json");

            response.Headers.TryAddWithoutValidation("Docker-Content-Digest", DemoDigest);
            return Task.FromResult(response);
        }

        if (request.Method == HttpMethod.Get && path == $"/v2/team-a/demo-app/blobs/{ConfigDigest}")
        {
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "architecture": "amd64",
                  "os": "linux",
                  "created": "2026-11-14T12:00:00Z"
                }
                """));
        }

        if ((request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
            && (path == "/v2/team-a/demo-app/manifests/multi-arch" || path == $"/v2/team-a/demo-app/manifests/{MultiArchIndexDigest}"))
        {
            var response = JsonResponse(
                HttpStatusCode.OK,
                $$"""
                {
                  "schemaVersion": 2,
                  "mediaType": "application/vnd.oci.image.index.v1+json",
                  "manifests": [
                    {
                      "mediaType": "application/vnd.oci.image.manifest.v1+json",
                      "size": 512,
                      "digest": "{{AttestationDigest}}",
                      "platform": {
                        "architecture": "unknown",
                        "os": "unknown"
                      }
                    },
                    {
                      "mediaType": "application/vnd.oci.image.manifest.v1+json",
                      "size": 1024,
                      "digest": "{{MultiArchArm64Digest}}",
                      "platform": {
                        "architecture": "arm64",
                        "os": "linux",
                        "variant": "v8"
                      }
                    },
                    {
                      "mediaType": "application/vnd.oci.image.manifest.v1+json",
                      "size": 1024,
                      "digest": "{{DemoDigest}}",
                      "platform": {
                        "architecture": "amd64",
                        "os": "linux"
                      }
                    }
                  ]
                }
                """,
                "application/vnd.oci.image.index.v1+json");

            response.Headers.TryAddWithoutValidation("Docker-Content-Digest", MultiArchIndexDigest);
            return Task.FromResult(response);
        }

        if ((request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
            && path == $"/v2/team-a/demo-app/manifests/{MultiArchArm64Digest}")
        {
            var response = JsonResponse(
                HttpStatusCode.OK,
                $$"""
                {
                  "schemaVersion": 2,
                  "mediaType": "application/vnd.oci.image.manifest.v1+json",
                  "config": {
                    "mediaType": "application/vnd.oci.image.config.v1+json",
                    "size": 1024,
                    "digest": "{{Arm64ConfigDigest}}"
                  },
                  "layers": [
                    {
                      "mediaType": "application/vnd.oci.image.layer.v1.tar+gzip",
                      "size": 8192,
                      "digest": "{{Arm64LayerDigest}}"
                    }
                  ]
                }
                """,
                "application/vnd.oci.image.manifest.v1+json");

            response.Headers.TryAddWithoutValidation("Docker-Content-Digest", MultiArchArm64Digest);
            return Task.FromResult(response);
        }

        if (request.Method == HttpMethod.Get && path == $"/v2/team-a/demo-app/blobs/{Arm64ConfigDigest}")
        {
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "architecture": "arm64",
                  "os": "linux",
                  "created": "2026-11-14T13:00:00Z",
                  "config": {
                    "Entrypoint": ["/app/server"],
                    "ExposedPorts": { "5090/tcp": {} }
                  }
                }
                """));
        }

        if (request.Method == HttpMethod.Delete && path.StartsWith("/v2/team-a/demo-app/manifests/", StringComparison.OrdinalIgnoreCase))
        {
            var targetDigest = path["/v2/team-a/demo-app/manifests/".Length..];
            lock (_lock)
            {
                var removedAny = false;
                if (string.Equals(targetDigest, DemoDigest, StringComparison.OrdinalIgnoreCase))
                {
                    removedAny |= _demoTags.Remove("v1.0.0");
                }

                var matchingCustomTags = _customDemoTagMeta
                    .Where(kv => string.Equals(kv.Value.Digest, targetDigest, StringComparison.OrdinalIgnoreCase))
                    .Select(kv => kv.Key)
                    .ToList();

                foreach (var tag in matchingCustomTags)
                {
                    removedAny |= _demoTags.Remove(tag);
                    _customDemoTagMeta.Remove(tag);
                }

                if (!removedAny)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        }

        if ((request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
            && path.StartsWith("/v2/team-a/demo-app/manifests/", StringComparison.OrdinalIgnoreCase))
        {
            var refName = path["/v2/team-a/demo-app/manifests/".Length..];
            lock (_lock)
            {
                if (_customDemoTagMeta.TryGetValue(refName, out var meta) && _demoTags.Contains(refName))
                {
                    var response = JsonResponse(
                        HttpStatusCode.OK,
                        $$"""
                        {
                          "schemaVersion": 2,
                          "mediaType": "application/vnd.docker.distribution.manifest.v2+json",
                          "config": {
                            "mediaType": "application/vnd.docker.container.image.v1+json",
                            "size": 1024,
                            "digest": "{{meta.ConfigDigest}}"
                          },
                          "layers": [
                            {
                              "mediaType": "application/vnd.docker.image.rootfs.diff.tar.gzip",
                              "size": 4096,
                              "digest": "{{LayerDigest}}"
                            }
                          ]
                        }
                        """,
                        "application/vnd.docker.distribution.manifest.v2+json");

                    response.Headers.TryAddWithoutValidation("Docker-Content-Digest", meta.Digest);
                    return Task.FromResult(response);
                }
            }
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/v2/team-a/demo-app/blobs/sha256:cfg-", StringComparison.OrdinalIgnoreCase))
        {
            var cfgDigest = path["/v2/team-a/demo-app/blobs/".Length..];
            lock (_lock)
            {
                var found = _customDemoTagMeta.Values.FirstOrDefault(v => string.Equals(v.ConfigDigest, cfgDigest, StringComparison.OrdinalIgnoreCase));
                if (found.ConfigDigest is not null)
                {
                    // An empty CreatedIso models an image config without a "created" field.
                    var createdJson = string.IsNullOrEmpty(found.CreatedIso) ? string.Empty : $",\n  \"created\": \"{found.CreatedIso}\"";
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                        {
                          "architecture": "amd64",
                          "os": "linux"{{createdJson}}
                        }
                        """));
                }
            }
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private void RecordTokenSubject(AuthenticationHeaderValue? authorization)
    {
        if (authorization is null || !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(authorization.Parameter))
        {
            return;
        }

        var parts = authorization.Parameter.Split('.');
        if (parts.Length < 2)
        {
            return;
        }

        try
        {
            var payloadJson = Base64Url.DecodeFromChars(parts[1]);
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("sub", out var subProp) && subProp.GetString() is { Length: > 0 } sub)
            {
                lock (_lock)
                {
                    CapturedTokenSubjects.Add(sub);
                }
            }
        }
        catch
        {
            // Ignore malformed auth headers in fake handler
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json, string mediaType = "application/json")
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue(mediaType))
        };
    }
}
