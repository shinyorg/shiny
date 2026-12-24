using System.Runtime.CompilerServices;
using System.Threading.Channels;
using CoreFoundation;
using Foundation;
using Microsoft.Extensions.Logging;
using Shiny.Net.Discovery.Internals;

namespace Shiny.Net.Discovery;


/// <summary>
/// Browses and publishes through Bonjour (NSNetService), which talks to the system mDNSResponder
/// daemon rather than opening multicast sockets. That is why iOS apps using this do not need the
/// com.apple.developer.networking.multicast entitlement - only NSBonjourServices and
/// NSLocalNetworkUsageDescription in Info.plist.
/// </summary>
public class AppleMdnsManager(ILogger<AppleMdnsManager> logger) : IMdnsManager
{
    static readonly TimeSpan defaultResolveTimeout = TimeSpan.FromSeconds(5);


    public async IAsyncEnumerable<MdnsBrowseResult> Browse(
        MdnsBrowseConfig config,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(config);
        var serviceType = ServiceTypeParser.Parse(config.ServiceType, config.Domain);

        var channel = Channel.CreateUnbounded<MdnsBrowseResult>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false }
        );

        // NSNetService instances are only alive while something references them, and a resolve
        // in flight is easy to collect out from under. Hold them until we are done with each.
        var resolving = new Dictionary<string, NSNetService>();
        NSNetServiceBrowser? browser = null;

        // Bonjour reports an instance once per interface it is seen on (Wi-Fi and Ethernet, say), and
        // removes it once per interface too. Found goes out for the first sighting and Lost only when
        // the last one is gone - otherwise a service still reachable on one link is reported lost
        // when it leaves another. The browser's callbacks all run on the main queue.
        var sightings = new Dictionary<string, int>();

        void OnFound(object? sender, NSNetServiceEventArgs args)
        {
            var name = args.Service.Name;
            var count = sightings.GetValueOrDefault(name) + 1;
            sightings[name] = count;

            if (count == 1)
                this.OnServiceFound(args.Service, serviceType, config, channel, resolving);
        }

        void OnRemoved(object? sender, NSNetServiceEventArgs args)
        {
            var name = args.Service.Name;
            var count = sightings.GetValueOrDefault(name) - 1;
            if (count > 0)
            {
                sightings[name] = count;
                return;
            }
            sightings.Remove(name);

            NSNetService? inFlight;
            lock (resolving)
                resolving.Remove(args.Service.Name, out inFlight);

            inFlight?.Stop();

            channel.Writer.TryWrite(new MdnsBrowseResult(
                MdnsBrowseStatus.Lost,
                new MdnsService
                {
                    InstanceName = args.Service.Name,
                    ServiceType = serviceType.ServiceType,
                    Domain = serviceType.Domain
                }
            ));
        }

        void OnNotSearched(object? sender, NSNetServiceErrorEventArgs args)
        {
            var error = Describe(args.Errors);
            logger.LogError("Bonjour refused to browse {ServiceType} - {Error}", serviceType.ServiceType, error);
            channel.Writer.TryComplete(new MdnsException(
                $"Bonjour refused to browse '{serviceType.ServiceType}' ({error}). Check that it is listed in the NSBonjourServices array in Info.plist."
            ));
        }

        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            browser = new NSNetServiceBrowser();
            browser.FoundService += OnFound;
            browser.ServiceRemoved += OnRemoved;
            browser.NotSearched += OnNotSearched;
            browser.SearchForServices(serviceType.ServiceType.ToBonjour(), serviceType.Domain.ToBonjour());
        });

        try
        {
            await foreach (var result in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return result;
        }
        finally
        {
            DispatchQueue.MainQueue.DispatchAsync(() =>
            {
                if (browser != null)
                {
                    browser.FoundService -= OnFound;
                    browser.ServiceRemoved -= OnRemoved;
                    browser.NotSearched -= OnNotSearched;
                    browser.Stop();
                    browser.Dispose();
                }

                lock (resolving)
                {
                    foreach (var service in resolving.Values)
                        service.Stop();

                    resolving.Clear();
                }
            });
        }
    }


    void OnServiceFound(
        NSNetService service,
        ServiceTypeInfo serviceType,
        MdnsBrowseConfig config,
        Channel<MdnsBrowseResult> channel,
        Dictionary<string, NSNetService> resolving
    )
    {
        if (!config.ResolveServices)
        {
            channel.Writer.TryWrite(new MdnsBrowseResult(
                MdnsBrowseStatus.Found,
                new MdnsService
                {
                    InstanceName = service.Name,
                    ServiceType = serviceType.ServiceType,
                    Domain = serviceType.Domain
                }
            ));
            return;
        }

        lock (resolving)
        {
            // Bonjour reports an instance once per interface. Resolving each copy would emit it twice,
            // and overwriting the entry would unroot the first copy mid-resolve.
            if (!resolving.TryAdd(service.Name, service))
                return;
        }

        void OnResolved(object? sender, EventArgs args)
        {
            if (Complete())
                channel.Writer.TryWrite(new MdnsBrowseResult(MdnsBrowseStatus.Found, Convert(service, serviceType)));
        }

        void OnFailed(object? sender, NSNetServiceErrorEventArgs args)
        {
            logger.LogDebug("Could not resolve {Name} - {Error}", service.Name, Describe(args.Errors));

            // still surface it: the caller learns the instance exists even without an endpoint
            if (Complete())
                channel.Writer.TryWrite(new MdnsBrowseResult(MdnsBrowseStatus.Found, Convert(service, serviceType)));
        }

        // returns false when the instance was removed (or the browse ended) while it resolved - a
        // Found then would resurrect a service the caller was already told is gone
        bool Complete()
        {
            // unhook before dropping the reference so the handlers cannot fire against a
            // service the browse has already finished with
            service.AddressResolved -= OnResolved;
            service.ResolveFailure -= OnFailed;

            lock (resolving)
            {
                if (resolving.TryGetValue(service.Name, out var current) && current == service)
                {
                    resolving.Remove(service.Name);
                    return true;
                }
                return false;
            }
        }

        service.AddressResolved += OnResolved;
        service.ResolveFailure += OnFailed;
        service.Resolve(config.ResolveTimeout.TotalSeconds);
    }


    public async Task<MdnsService?> Resolve(
        string instanceName,
        string serviceType,
        TimeSpan? timeout = null,
        CancellationToken ct = default
    )
    {
        ServiceTypeParser.ValidateInstanceName(instanceName);
        var info = ServiceTypeParser.Parse(serviceType);
        var window = timeout ?? defaultResolveTimeout;
        var completion = new TaskCompletionSource<MdnsService?>(TaskCreationOptions.RunContinuationsAsynchronously);
        NSNetService? service = null;

        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            var resolvingService = new NSNetService(info.Domain.ToBonjour(), info.ServiceType.ToBonjour(), instanceName);
            service = resolvingService;

            resolvingService.AddressResolved += (_, _) =>
            {
                completion.TrySetResult(Convert(resolvingService, info));
                StopResolve(resolvingService);
            };
            resolvingService.ResolveFailure += (_, args) =>
            {
                logger.LogDebug("Could not resolve {Name} - {Error}", instanceName, Describe(args.Errors));
                completion.TrySetResult(null);
                StopResolve(resolvingService);
            };

            // same GC trap as publishing: only the service's own handlers reference it until Bonjour
            // calls back, so it is rooted for the duration of the resolve
            lock (resolvingServices)
                resolvingServices.Add(resolvingService);

            resolvingService.Resolve(window.TotalSeconds);
        });

        try
        {
            return await completion.Task.WaitAsync(window, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogDebug("Resolving {Name} timed out after {Timeout}", instanceName, window);
            return null;
        }
        finally
        {
            // timed out or cancelled - stop the resolve so it does not outlive the call
            DispatchQueue.MainQueue.DispatchAsync(() =>
            {
                if (service != null)
                    StopResolve(service);
            });
        }
    }


    static readonly HashSet<NSNetService> resolvingServices = [];


    static void StopResolve(NSNetService service)
    {
        bool removed;
        lock (resolvingServices)
            removed = resolvingServices.Remove(service);

        if (removed)
            service.Stop();
    }


    // Until Bonjour calls back, nothing but the service's own event handlers references a publishing
    // NSNetService - the same trap as a resolve in flight - so the GC collects it and neither Published
    // nor PublishFailure ever fires. Root each one here until it reports back or is cancelled.
    static readonly HashSet<NSNetService> publishing = [];


    public async Task<IMdnsPublication> Publish(MdnsServiceRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ServiceTypeParser.ValidateInstanceName(registration.InstanceName);

        if (registration.Port is <= 0 or > 65535)
            throw new MdnsException($"The port must be between 1 and 65535 but was {registration.Port}.");

        var serviceType = ServiceTypeParser.Parse(registration.ServiceType, registration.Domain);
        var tcs = new TaskCompletionSource<IMdnsPublication>(TaskCreationOptions.RunContinuationsAsynchronously);
        NSNetService? service = null;

        DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                service = new NSNetService(
                    serviceType.Domain.ToBonjour(),
                    serviceType.ServiceType.ToBonjour(),
                    registration.InstanceName,
                    registration.Port
                );

                if (registration.TxtRecords?.Count > 0)
                    service.SetTxtRecordData(registration.TxtRecords.ToTxtRecordData());

                var published = service;
                service.Published += (_, _) =>
                {
                    Unroot(published);
                    tcs.TrySetResult(new ApplePublication(published, serviceType, registration.Port));
                };
                service.PublishFailure += (_, args) =>
                {
                    Unroot(published);
                    published.Dispose();
                    tcs.TrySetException(
                        new MdnsException($"Bonjour refused to publish '{registration.InstanceName}' - {Describe(args.Errors)}")
                    );
                };

                lock (publishing)
                    publishing.Add(service);

                // the default (no NoAutoRename option) lets Bonjour resolve name conflicts by
                // appending " (2)", which is exactly the contract IMdnsPublication documents
                service.Publish();
            }
            catch (Exception ex)
            {
                if (service != null)
                {
                    Unroot(service);
                    service.Dispose();
                }
                tcs.TrySetException(new MdnsException($"Failed to publish '{registration.InstanceName}'", ex));
            }
        });

        // cancelling a publish still in flight must withdraw it, not just stop waiting - otherwise
        // the service is advertised with nothing holding a publication to take it down
        await using var cancellation = ct.Register(() => DispatchQueue.MainQueue.DispatchAsync(() =>
        {
            if (service == null || !tcs.TrySetCanceled(ct))
                return;

            Unroot(service);
            service.Stop();
            service.Dispose();
        }));

        return await tcs.Task.ConfigureAwait(false);
    }


    static void Unroot(NSNetService service)
    {
        lock (publishing)
            publishing.Remove(service);
    }


    static MdnsService Convert(NSNetService service, ServiceTypeInfo serviceType)
    {
        var addresses = service.Addresses?
            .Select(x => x.ToIPAddress())
            .Where(x => x != null)
            .Select(x => x!)
            .Distinct()
            .ToList() ?? [];

        return new MdnsService
        {
            InstanceName = service.Name,
            ServiceType = serviceType.ServiceType,
            Domain = serviceType.Domain,
            HostName = service.HostName?.TrimEnd('.'),
            Port = (int)service.Port,
            Addresses = addresses,
            TxtRecords = service.GetTxtRecordData().ToTxtRecords()
        };
    }


    static string Describe(NSDictionary? errors)
    {
        if (errors == null || errors.Count == 0)
            return "no error detail";

        return String.Join(", ", errors.Select(x => $"{x.Key}={x.Value}"));
    }
}
