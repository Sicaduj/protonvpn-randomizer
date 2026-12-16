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

using NSubstitute;
using ProtonVPN.Client.EventMessaging.Contracts;
using ProtonVPN.Client.Logic.Auth.Contracts;
using ProtonVPN.Client.Logic.Connection.Contracts.Enums;
using ProtonVPN.Client.Logic.Connection.Contracts.Messages;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Features;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Locations.Countries;
using ProtonVPN.Client.Logic.Connection.Contracts.Models.Intents.Locations.Servers;
using ProtonVPN.Client.Logic.Connection.Contracts.RequestCreators;
using ProtonVPN.Client.Logic.Servers.Contracts.Models;
using ProtonVPN.Client.Logic.Connection.GuestHole;
using ProtonVPN.Client.Logic.Connection.Statistics;
using ProtonVPN.Client.Logic.Servers.Contracts;
using ProtonVPN.Client.Logic.Services.Contracts;
using ProtonVPN.Client.Logic.Users.Contracts.Messages;
using ProtonVPN.Client.Settings.Contracts;
using ProtonVPN.EntityMapping.Contracts;
using ProtonVPN.Logging.Contracts;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Crypto;
using ProtonVPN.ProcessCommunication.Contracts.Entities.LocalAgent;
using ProtonVPN.ProcessCommunication.Contracts.Entities.Vpn;
using ProtonVPN.StatisticalEvents.Contracts.Dimensions;

namespace ProtonVPN.Client.Logic.Connection.Tests;

[TestClass]
public class ConnectionManagerTest
{
    private const int PAID_PLAN_TIER = 2;

    private ILogger? _logger;
    private ISettings? _settings;
    private IVpnServiceCaller? _vpnServiceCaller;
    private IEventMessageSender? _eventMessageSender;
    private IEntityMapper? _entityMapper;
    private IConnectionRequestCreator? _connectionRequestCreator;
    private IReconnectionRequestCreator? _reconnectionRequestCreator;
    private IDisconnectionRequestCreator? _disconnectionRequestCreator;
    private IServersLoader? _serversLoader;
    private IFavoriteServersStorage? _favoriteServersStorage;
    private IGuestHoleServersFileStorage? _guestHoleServersFileStorage;
    private IGuestHoleConnectionRequestCreator? _guestHoleConnectionRequestCreator;
    private IGuestHoleDisconnectionRequestCreator? _guestHoleDisconnectionRequestCreator;
    private IConnectionStatisticalEventsManager? _statisticalEventManager;
    private IConnectionKeyManager? _connectionKeyManager;
    private IServersUpdater? _serversUpdater;

    [TestInitialize]
    public void Initialize()
    {
        _logger = Substitute.For<ILogger>();
        _settings = Substitute.For<ISettings>();
        _vpnServiceCaller = Substitute.For<IVpnServiceCaller>();
        _eventMessageSender = Substitute.For<IEventMessageSender>();
        _entityMapper = Substitute.For<IEntityMapper>();
        _connectionRequestCreator = Substitute.For<IConnectionRequestCreator>();
        _reconnectionRequestCreator = Substitute.For<IReconnectionRequestCreator>();
        _disconnectionRequestCreator = Substitute.For<IDisconnectionRequestCreator>();
        _serversLoader = Substitute.For<IServersLoader>();
        _favoriteServersStorage = Substitute.For<IFavoriteServersStorage>();
        _guestHoleServersFileStorage = Substitute.For<IGuestHoleServersFileStorage>();
        _guestHoleConnectionRequestCreator = Substitute.For<IGuestHoleConnectionRequestCreator>();
        _guestHoleDisconnectionRequestCreator = Substitute.For<IGuestHoleDisconnectionRequestCreator>();
        _statisticalEventManager = Substitute.For<IConnectionStatisticalEventsManager>();
        _connectionKeyManager = Substitute.For<IConnectionKeyManager>();
        _serversUpdater = Substitute.For<IServersUpdater>();

        _connectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(GetConnectionRequestIpcEntity());
        _reconnectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>()).Returns(GetConnectionRequestIpcEntity());
    }

    [TestCleanup]
    public virtual void Cleanup()
    {
        _logger = null;
        _settings = null;
        _vpnServiceCaller = null;
        _eventMessageSender = null;
        _entityMapper = null;
        _connectionRequestCreator = null;
        _reconnectionRequestCreator = null;
        _disconnectionRequestCreator = null;
        _serversLoader = null;
        _favoriteServersStorage = null;
        _guestHoleServersFileStorage = null;
        _guestHoleConnectionRequestCreator = null;
        _guestHoleDisconnectionRequestCreator = null;
        _statisticalEventManager = null;
        _connectionKeyManager = null;
        _serversUpdater = null;
    }

    [TestMethod]
    public async Task ConnectAsync_UpdatesOverdueLoads_BeforeCreatingTheRequest()
    {
        // Act
        await GetConnectionManager().ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));

        // Assert
        Received.InOrder(() =>
        {
            _serversUpdater!.UpdateOverdueLoadsAsync();
            _connectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>());
        });
    }

    [TestMethod]
    public async Task ReconnectAsync_UpdatesOverdueLoads_BeforeCreatingTheRequest()
    {
        // Arrange
        ConnectionManager connectionManager = GetConnectionManager();
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, GetConnectionIntent(new TorFeatureIntent()));
        _serversUpdater!.ClearReceivedCalls();

        // Act
        await connectionManager.ReconnectAsync(VpnTriggerDimension.Auto);

        // Assert
        Received.InOrder(() =>
        {
            _serversUpdater!.UpdateOverdueLoadsAsync();
            _reconnectionRequestCreator!.CreateAsync(Arg.Any<IConnectionIntent>());
        });
    }

    [TestMethod]
    [DataRow(typeof(SecureCoreFeatureIntent))]
    [DataRow(typeof(TorFeatureIntent))]
    public async Task ConnectAsync_ShouldNot_ChangeConnectionIntentWhenPortForwardingEnabledAsync(Type featureIntentType)
    {
        // Arrange
        _settings!.IsPortForwardingEnabled.Returns(true);
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));

        ConnectionManager connectionManager = GetConnectionManager();
        IFeatureIntent featureIntent = GetFeatureIntent(featureIntentType);
        IConnectionIntent connectionIntent = GetConnectionIntent(featureIntent);

        // Act
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, connectionIntent);

        // Assert
        Assert.IsTrue(connectionManager.CurrentConnectionIntent?.IsSameAs(connectionIntent));
    }

    [TestMethod]
    [DataRow(typeof(SecureCoreFeatureIntent))]
    [DataRow(typeof(TorFeatureIntent))]
    public async Task ConnectAsync_ShouldNot_ChangeConnectionIntentWhenPortForwardingDisabledAsync(Type featureIntentType)
    {
        // Arrange
        _settings!.IsPortForwardingEnabled.Returns(false);
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));

        ConnectionManager connectionManager = GetConnectionManager();
        IFeatureIntent featureIntent = GetFeatureIntent(featureIntentType);
        IConnectionIntent connectionIntent = GetConnectionIntent(featureIntent);

        // Act
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, connectionIntent);

        // Assert
        Assert.IsTrue(connectionManager.CurrentConnectionIntent?.IsSameAs(connectionIntent));
    }

    [TestMethod]
    [DataRow(typeof(SecureCoreFeatureIntent))]
    [DataRow(typeof(TorFeatureIntent))]
    public async Task ReconnectAsync_ShouldNot_ChangeConnectionIntentWhenPortForwardingEnabledAsync(Type featureIntentType)
    {
        // Arrange
        _settings!.IsPortForwardingEnabled.Returns(true);
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));

        ConnectionManager connectionManager = GetConnectionManager();
        IFeatureIntent featureIntent = GetFeatureIntent(featureIntentType);
        IConnectionIntent connectionIntent = GetConnectionIntent(featureIntent);

        // Act
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, connectionIntent);
        await connectionManager.ReconnectAsync(VpnTriggerDimension.Auto);

        // Assert
        Assert.IsTrue(connectionManager.CurrentConnectionIntent?.IsSameAs(connectionIntent));
    }

    [TestMethod]
    public async Task HandleAsync_ShouldSendMessageWithInnerChangeButNoStatusChange_WhenInnerStatusesMapToSameConnectionStatusAsync()
    {
        // Arrange
        SetupStatusMapping();
        ConnectionManager connectionManager = GetConnectionManager();

        // Act
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting));
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Authenticating));
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.AssigningIp));

        // Assert
        _eventMessageSender!.Received(3).Send(Arg.Any<ConnectionStatusChangedMessage>());
        _eventMessageSender!.Received(2).Send(Arg.Is<ConnectionStatusChangedMessage>(
            m => m.ConnectionStatus == ConnectionStatus.Connecting && !m.HasConnectionStatusChanged && m.HasInnerStatusOrErrorChanged));
    }

    [TestMethod]
    public async Task HandleAsync_ShouldSendMessageWithInnerChange_WhenErrorChangesForSameConnectionStatusAsync()
    {
        // Arrange
        SetupStatusMapping();
        ConnectionManager connectionManager = GetConnectionManager();

        // Act
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting, VpnErrorTypeIpcEntity.None));
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting, VpnErrorTypeIpcEntity.Unpaid));

        // Assert
        _eventMessageSender!.Received(1).Send(Arg.Is<ConnectionStatusChangedMessage>(
            m => m.ConnectionStatus == ConnectionStatus.Connecting && !m.HasConnectionStatusChanged && m.HasInnerStatusOrErrorChanged));
    }

    [TestMethod]
    public async Task HandleAsync_ShouldSendMessageWithConnectionIntentChanged_WhenConnectingToDifferentIntentAsync()
    {
        // Arrange
        _settings!.VpnPlan.Returns(new VpnPlan(string.Empty, string.Empty, PAID_PLAN_TIER, false));
        SetupStatusMapping();
        ConnectionManager connectionManager = GetConnectionManager();
        IConnectionIntent firstIntent = GetConnectionIntent(GetFeatureIntent(typeof(TorFeatureIntent)));
        IConnectionIntent secondIntent = GetConnectionIntent(GetFeatureIntent(typeof(SecureCoreFeatureIntent)));

        // The very first status update is always force-sent (and thus reports every flag as changed),
        // so it is consumed here to observe the steady-state behavior below.
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, firstIntent);
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting));
        _eventMessageSender!.ClearReceivedCalls();

        // Act
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Authenticating));
        await connectionManager.ConnectAsync(VpnTriggerDimension.Auto, secondIntent);
        await connectionManager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Connecting));

        // Assert
        _eventMessageSender!.Received(1).Send(Arg.Is<ConnectionStatusChangedMessage>(
            m => m.ConnectionStatus == ConnectionStatus.Connecting && !m.HasConnectionIntentChanged));
        _eventMessageSender!.Received(1).Send(Arg.Is<ConnectionStatusChangedMessage>(
            m => m.ConnectionStatus == ConnectionStatus.Connecting && m.HasConnectionIntentChanged));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Randomizer_WaitsForConnectionAndSwitchesOnlyToEligibleServers(bool hasAlternative)
    {
        SetupStatusMapping();
        _settings!.VpnPlan.Returns(new VpnPlan("Plus", "vpnplus", PAID_PLAN_TIER, false));
        Server first = ServerListGeneratorTests.CreateServer("first", "US");
        Server offline = ServerListGeneratorTests.CreateServer("offline", "US");
        offline.Status = 0;
        List<Server> servers = [first, offline, ServerListGeneratorTests.CreateServer("foreign", "CA")];
        _serversLoader!.GetServers().Returns(servers);

        TimeProvider clock = Substitute.For<TimeProvider>();
        TaskCompletionSource<Action> interval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.CreateTimer(Arg.Any<TimerCallback>(), Arg.Any<object>(), TimeSpan.FromMinutes(7), Timeout.InfiniteTimeSpan)
            .Returns(call =>
            {
                interval.TrySetResult(() => call.Arg<TimerCallback>()(call[1]));
                return Substitute.For<ITimer>();
            });

        ConnectionManager manager = GetConnectionManager(clock);
        try
        {
            manager.StartRandomizer(7);
            manager.StartRandomizer(7);
            await _vpnServiceCaller!.Received(1).ConnectAsync(Arg.Any<ConnectionRequestIpcEntity>());
            Assert.AreEqual("first", ((SingleServerLocationIntent)manager.CurrentConnectionIntent!.Location).Server.Id);
            Assert.IsFalse(interval.Task.IsCompleted);

            VpnStateIpcEntity connected = GetVpnStateIpcEntity(VpnStatusIpcEntity.Connected);
            connected.EndpointIp = first.Servers[0].EntryIp;
            connected.Label = first.Servers[0].Label;
            await manager.HandleAsync(connected);
            Action expire = await interval.Task.WaitAsync(TimeSpan.FromSeconds(3));
            _eventMessageSender!.Received().Send(Arg.Is<ConnectionStatusChangedMessage>(
                m => m.IsRandomizerSwitch && m.ConnectionStatus == ConnectionStatus.Connected));

            if (hasAlternative)
            {
                servers.Add(ServerListGeneratorTests.CreateServer("second", "US"));
            }

            TaskCompletionSource switched = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _vpnServiceCaller!.ConnectAsync(Arg.Any<ConnectionRequestIpcEntity>()).Returns(_ =>
            {
                switched.TrySetResult();
                return Task.CompletedTask;
            });
            expire();
            await switched.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.AreEqual(hasAlternative ? "second" : "first",
                ((SingleServerLocationIntent)manager.CurrentConnectionIntent!.Location).Server.Id);
        }
        finally
        {
            manager.StopRandomizer();
        }

        Assert.IsFalse(manager.IsRandomizerActive);
        await _vpnServiceCaller!.DidNotReceive().DisconnectAsync(Arg.Any<DisconnectionRequestIpcEntity>());
        await manager.ConnectAsync(VpnTriggerDimension.ConnectionCard);
        await manager.HandleAsync(GetVpnStateIpcEntity(VpnStatusIpcEntity.Disconnected));
        _eventMessageSender!.Received().Send(Arg.Is<ConnectionStatusChangedMessage>(
            m => !m.IsRandomizerSwitch && m.ConnectionStatus == ConnectionStatus.Disconnected));
    }

    [TestMethod]
    public async Task Randomizer_StopDuringInterval_CancelsTimerAndLeavesConnectionAlone()
    {
        SetupStatusMapping();
        _settings!.VpnPlan.Returns(new VpnPlan("Plus", "vpnplus", PAID_PLAN_TIER, false));
        Server server = ServerListGeneratorTests.CreateServer("only", "US");
        _serversLoader!.GetServers().Returns([server]);
        TimeProvider clock = Substitute.For<TimeProvider>();
        ITimer timer = Substitute.For<ITimer>();
        TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        timer.When(t => t.Dispose()).Do(_ => disposed.TrySetResult());
        TaskCompletionSource scheduled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.CreateTimer(Arg.Any<TimerCallback>(), Arg.Any<object>(), TimeSpan.FromMinutes(2), Timeout.InfiniteTimeSpan)
            .Returns(_ =>
            {
                scheduled.TrySetResult();
                return timer;
            });

        ConnectionManager manager = GetConnectionManager(clock);
        manager.StartRandomizer(2);
        VpnStateIpcEntity connected = GetVpnStateIpcEntity(VpnStatusIpcEntity.Connected);
        connected.EndpointIp = server.Servers[0].EntryIp;
        connected.Label = server.Servers[0].Label;
        await manager.HandleAsync(connected);
        await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(3));

        manager.StopRandomizer();

        Assert.IsTrue(manager.IsConnected);
        Assert.IsFalse(manager.IsRandomizerActive);
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await _vpnServiceCaller!.Received(1).ConnectAsync(Arg.Any<ConnectionRequestIpcEntity>());
        await _vpnServiceCaller!.DidNotReceive().DisconnectAsync(Arg.Any<DisconnectionRequestIpcEntity>());
    }

    [TestMethod]
    public async Task Randomizer_NoEligibleServer_ReportsNoServersWithoutChangingConnection()
    {
        _settings!.VpnPlan.Returns(new VpnPlan("Plus", "vpnplus", PAID_PLAN_TIER, false));
        _serversLoader!.GetServers().Returns([ServerListGeneratorTests.CreateServer("foreign", "CA")]);
        ConnectionManager manager = GetConnectionManager();

        manager.StartRandomizer(1);
        manager.StopRandomizer();

        _eventMessageSender!.Received().Send(Arg.Is<ConnectionErrorMessage>(m => m.VpnError == VpnError.NoServers));
        await _vpnServiceCaller!.DidNotReceive().ConnectAsync(Arg.Any<ConnectionRequestIpcEntity>());
        await _vpnServiceCaller!.DidNotReceive().DisconnectAsync(Arg.Any<DisconnectionRequestIpcEntity>());
    }

    private void SetupStatusMapping()
    {
        _entityMapper!.Map<VpnStatusIpcEntity, ConnectionStatus>(Arg.Any<VpnStatusIpcEntity>())
            .Returns(callInfo => callInfo.Arg<VpnStatusIpcEntity>() switch
            {
                VpnStatusIpcEntity.Disconnected or VpnStatusIpcEntity.Disconnecting => ConnectionStatus.Disconnected,
                VpnStatusIpcEntity.Connected => ConnectionStatus.Connected,
                _ => ConnectionStatus.Connecting
            });
    }

    private VpnStateIpcEntity GetVpnStateIpcEntity(
        VpnStatusIpcEntity status,
        VpnErrorTypeIpcEntity error = VpnErrorTypeIpcEntity.None)
    {
        return new VpnStateIpcEntity
        {
            Status = status,
            Error = error,
            EndpointIp = string.Empty,
            Label = string.Empty,
            ConnectionCertificatePem = string.Empty,
        };
    }

    private ConnectionRequestIpcEntity GetConnectionRequestIpcEntity()
    {
        return new ConnectionRequestIpcEntity()
        {
            Servers = [new VpnServerIpcEntity()],
            Credentials = new VpnCredentialsIpcEntity
            {
                Certificate = new ConnectionCertificateIpcEntity()
                {
                    Pem = "pem",
                    ExpirationDateUtc = DateTime.Now.AddDays(1)
                },
                ClientKeyPair = new AsymmetricKeyPairIpcEntity
                {
                    PublicKey = new PublicKeyIpcEntity(),
                    SecretKey = new SecretKeyIpcEntity(),
                }
            }
        };
    }

    private ConnectionManager GetConnectionManager(TimeProvider? timeProvider = null)
    {
        return new(
            _logger!,
            _settings!,
            _vpnServiceCaller!,
            _eventMessageSender!,
            _entityMapper!,
            _connectionRequestCreator!,
            _reconnectionRequestCreator!,
            _disconnectionRequestCreator!,
            _serversLoader!,
            _favoriteServersStorage!,
            _guestHoleServersFileStorage!,
            _guestHoleConnectionRequestCreator!,
            _guestHoleDisconnectionRequestCreator!,
            _statisticalEventManager!,
            _connectionKeyManager!,
            _serversUpdater!, timeProvider);
    }

    private IConnectionIntent GetConnectionIntent(IFeatureIntent featureIntent)
    {
        return new ConnectionIntent(SingleCountryLocationIntent.From("US"), featureIntent);
    }

    private IFeatureIntent GetFeatureIntent(Type type)
    {
        return (Activator.CreateInstance(type) as IFeatureIntent)!;
    }
}