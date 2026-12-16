/*
 * Copyright (c) 2026 Proton AG
 *
 * This file is part of ProtonVPN.
 *
 * ProtonVPN is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * ProtonVPN is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with ProtonVPN.  If not, see <https://www.gnu.org/licenses/>.
 */

using ProtonVPN.Client.Logic.Auth.Contracts.Messages;
using ProtonVPN.Client.Logic.Connection.Contracts.Enums;
using ProtonVPN.Client.Logic.Connection.Contracts.Messages;
using ProtonVPN.Client.Logic.Connection.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Locations.Servers;
using ProtonVPN.Client.Logic.Servers.Contracts.Models;
using ProtonVPN.Common.Core.Extensions;
using ProtonVPN.Logging.Contracts.Events.ConnectionLogs;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;
using ProtonVPN.StatisticalEvents.Contracts.Dimensions;
using VpnProtocol = ProtonVPN.Common.Core.Networking.VpnProtocol;

namespace ProtonVPN.Client.Logic.Connection;

// Keep smart reconnect from widening an automatic request to another country.
internal sealed class RandomizerIntent(Server server) : ConnectionIntent(
    SingleServerLocationIntent.From(server.ExitCountry, server.State, server.City, ServerInfo.From(server.Id, server.Name)));

public partial class ConnectionManager
{
    private sealed class PendingSwitch(RandomizerIntent intent) : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        public RandomizerIntent Intent { get; } = intent;
    }

    private readonly TimeProvider _timeProvider;
    private CancellationTokenSource? _randomizer;
    private PendingSwitch? _pendingSwitch;

    public bool IsRandomizerActive => _randomizer is not null;

    public void StartRandomizer(int minutes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minutes);
        if (!_settings.VpnPlan.IsPaid)
        {
            return;
        }

        CancellationTokenSource source = new();
        CancellationToken token = source.Token;
        if (Interlocked.CompareExchange(ref _randomizer, source, null) is not null)
        {
            source.Dispose();
            return;
        }

        RunRandomizerAsync(minutes, token).FireAndForget();
    }

    public void StopRandomizer()
    {
        CancellationTokenSource? source = Interlocked.Exchange(ref _randomizer, null);
        source?.Cancel();
        source?.Dispose();
    }

    public void Receive(LoggedOutMessage message) => StopRandomizer();

    private async Task RunRandomizerAsync(int minutes, CancellationToken token)
    {
        string? lastServerId = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await _serversUpdater.UpdateOverdueLoadsAsync();
                    token.ThrowIfCancellationRequested();
                    Server? server = PickRandomServer(CurrentConnectionDetails?.Server.Id ?? lastServerId);
                    if (server is null)
                    {
                        _eventMessageSender.Send(new ConnectionErrorMessage { VpnError = VpnError.NoServers });
                    }
                    else
                    {
                        await SwitchServerAsync(server, token);
                        lastServerId = server.Id;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    _logger.Error<ConnectionErrorLog>("Randomizer connection attempt failed.", ex);
                }

                // Task.Delay has a per-call limit of about 49 days.
                for (int remaining = minutes; remaining > 0; remaining -= 1440)
                {
                    await Task.Delay(TimeSpan.FromMinutes(Math.Min(remaining, 1440)), _timeProvider, token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private Server? PickRandomServer(string? lastServerId)
    {
        int tier = _settings.VpnPlan.MaxTier;
        if (tier <= 0)
        {
            return null;
        }

        IList<VpnProtocol> protocols = _connectionRequestCreator.GetPreferredProtocols();
        List<Server> candidates = _serversLoader.GetServers()
            .Where(s => s.ExitCountry == "US" && s.IsStandard() && s.IsVisible && s.IsAutoconnectable
                && (int)s.Tier <= tier && s.IsAvailable(protocols))
            .ToList();
        if (candidates.Count > 1)
        {
            candidates.RemoveAll(s => s.Id == lastServerId);
        }

        return candidates.Count == 0 ? null : candidates[Random.Shared.Next(candidates.Count)];
    }

    private async Task SwitchServerAsync(Server server, CancellationToken token)
    {
        RandomizerIntent intent = new(server);
        ConnectionRequestIpcEntity request = await _connectionRequestCreator.CreateAsync(intent);
        token.ThrowIfCancellationRequested();

        if (!_settings.VpnPlan.IsPaid || _isGuestHoleActive)
        {
            return;
        }

        // The service switches tunnels on Connect, just as when selecting a server manually.
        _statisticalEventManager.SetConnectionAttempt(VpnTriggerDimension.Auto, ConnectionStatus);
        CurrentConnectionIntent = new ConnectionIntent(intent.Location);
        PendingSwitch completion = new(intent);
        _pendingSwitch = completion;
        try
        {
            bool accepted = await SendRequestIfValidAsync(request);
            if (accepted || !IsDisconnected)
            {
                // Even after Stop, keep the in-flight switch silent until the service
                // reports a terminal state. Bound the wait in case IPC fails silently.
                await completion.Task.WaitAsync(TimeSpan.FromMinutes(5), _timeProvider);
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingSwitch, null, completion);
        }
    }

    private void CompleteRandomizerSwitch() =>
        Interlocked.Exchange(ref _pendingSwitch, null)?.TrySetResult();
}
