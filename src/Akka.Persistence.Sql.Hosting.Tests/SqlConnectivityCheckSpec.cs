// -----------------------------------------------------------------------
//  <copyright file="SqlConnectivityCheckSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Hosting;
using Akka.Persistence.Sql.Tests.Common.Containers;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace Akka.Persistence.Sql.Hosting.Tests
{
    public class SqliteConnectivityCheckSpec : IAsyncLifetime
    {
        private readonly SqliteContainer _container;
        private readonly ITestOutputHelper _output;

        public SqliteConnectivityCheckSpec(ITestOutputHelper output)
        {
            _output = output;
            _container = new SqliteContainer();
        }

        public async ValueTask InitializeAsync()
        {
            await _container.InitializeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _container.DisposeAsync();
        }

        [Fact]
        public async Task Journal_Connectivity_Check_Should_Return_Healthy_When_Connected()
        {
            // Arrange
            var check = new SqlJournalConnectivityCheck(
                _container.ConnectionString,
                _container.ProviderName,
                "sql");

            var context = new AkkaHealthCheckContext(null!);

            // Act
            var result = await check.CheckHealthAsync(context, CancellationToken.None);

            // Assert
            Assert.Equal(HealthStatus.Healthy, result.Status);
            Assert.Contains("successful", result.Description);
        }

        [Fact]
        public async Task Journal_Connectivity_Check_Should_Return_Unhealthy_When_Disconnected()
        {
            // Arrange
            var check = new SqlJournalConnectivityCheck(
                "invalid-connection-string",
                _container.ProviderName,
                "sql");

            var context = new AkkaHealthCheckContext(null!);

            // Act
            var result = await check.CheckHealthAsync(context, CancellationToken.None);

            // Assert
            Assert.Equal(HealthStatus.Unhealthy, result.Status);
            Assert.NotNull(result.Exception);
        }

        [Fact]
        public async Task Snapshot_Connectivity_Check_Should_Return_Healthy_When_Connected()
        {
            // Arrange
            var check = new SqlSnapshotStoreConnectivityCheck(
                _container.ConnectionString,
                _container.ProviderName,
                "sql");

            var context = new AkkaHealthCheckContext(null!);

            // Act
            var result = await check.CheckHealthAsync(context, CancellationToken.None);

            // Assert
            Assert.Equal(HealthStatus.Healthy, result.Status);
            Assert.Contains("successful", result.Description);
        }

        [Fact]
        public async Task Snapshot_Connectivity_Check_Should_Return_Unhealthy_When_Disconnected()
        {
            // Arrange
            var check = new SqlSnapshotStoreConnectivityCheck(
                "invalid-connection-string",
                _container.ProviderName,
                "sql");

            var context = new AkkaHealthCheckContext(null!);

            // Act
            var result = await check.CheckHealthAsync(context, CancellationToken.None);

            // Assert
            Assert.Equal(HealthStatus.Unhealthy, result.Status);
            Assert.NotNull(result.Exception);
        }

        [Fact]
        public void Journal_Connectivity_Check_Should_Require_ConnectionString()
        {
            // Act & Assert
            var action = () => new SqlJournalConnectivityCheck(null!, "SQLiteClassic", "sql");
            Assert.Throws<ArgumentNullException>("connectionString", action);
        }

        [Fact]
        public void Journal_Connectivity_Check_Should_Require_ProviderName()
        {
            // Act & Assert
            var action = () => new SqlJournalConnectivityCheck("valid-connection", null!, "sql");
            Assert.Throws<ArgumentNullException>("providerName", action);
        }

        [Fact]
        public void Journal_Connectivity_Check_Should_Require_JournalId()
        {
            // Act & Assert
            var action = () => new SqlJournalConnectivityCheck("valid-connection", "SQLiteClassic", null!);
            Assert.Throws<ArgumentNullException>("journalId", action);
        }

        [Fact]
        public void Snapshot_Connectivity_Check_Should_Require_ConnectionString()
        {
            // Act & Assert
            var action = () => new SqlSnapshotStoreConnectivityCheck(null!, "SQLiteClassic", "sql");
            Assert.Throws<ArgumentNullException>("connectionString", action);
        }

        [Fact]
        public void Snapshot_Connectivity_Check_Should_Require_ProviderName()
        {
            // Act & Assert
            var action = () => new SqlSnapshotStoreConnectivityCheck("valid-connection", null!, "sql");
            Assert.Throws<ArgumentNullException>("providerName", action);
        }

        [Fact]
        public void Snapshot_Connectivity_Check_Should_Require_SnapshotStoreId()
        {
            // Act & Assert
            var action = () => new SqlSnapshotStoreConnectivityCheck("valid-connection", "SQLiteClassic", null!);
            Assert.Throws<ArgumentNullException>("snapshotStoreId", action);
        }
    }
}
