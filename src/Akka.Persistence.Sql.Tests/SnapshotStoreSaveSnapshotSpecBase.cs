// -----------------------------------------------------------------------
//  <copyright file="SnapshotStoreSaveSnapshotSpecBase.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Persistence.TCK.Serialization;
using Akka.Persistence.TCK.Snapshot;
using Xunit;

namespace Akka.Persistence.Sql.Tests
{
    public abstract class SnapshotStoreSaveSnapshotSpecBase: SnapshotStoreSaveSnapshotSpec
    {
        protected SnapshotStoreSaveSnapshotSpecBase(Configuration.Config config, string actorSystemName, ITestOutputHelper? output = null) 
            : base(config, actorSystemName, output)
        {
            
        }
        
        [Fact(DisplayName = "Multiple SaveSnapshot invocation with default metadata should not throw")]
        public async Task MultipleSnapshotsWithDefaultMetadata()
        {
            var persistence = Persistence.Instance.Apply(Sys);
            var snapshotStore = persistence.SnapshotStoreFor(null);
            var snap = new TestPayload(SenderProbe.Ref);
        
            var now = DateTime.UtcNow;
            var metadata = new SnapshotMetadata(PersistenceId, 0, DateTime.MinValue);
            snapshotStore.Tell(new SaveSnapshot(metadata, snap), SenderProbe);
            var success = await SenderProbe.ExpectMsgAsync<SaveSnapshotSuccess>(TimeSpan.FromMinutes(10));
            Assert.Equal(metadata.PersistenceId, success.Metadata.PersistenceId);
            Assert.True(success.Metadata.Timestamp > now, $"Expected {success.Metadata.Timestamp:O} to be after {now:O}");
            Assert.Equal(metadata.SequenceNr, success.Metadata.SequenceNr);
        
            now = DateTime.UtcNow;
            metadata = new SnapshotMetadata(PersistenceId, 0, DateTime.MinValue);
            snapshotStore.Tell(new SaveSnapshot(metadata, 3), SenderProbe);
            success = await SenderProbe.ExpectMsgAsync<SaveSnapshotSuccess>();
            Assert.Equal(metadata.PersistenceId, success.Metadata.PersistenceId);
            Assert.True(success.Metadata.Timestamp > now, $"Expected {success.Metadata.Timestamp:O} to be after {now:O}");
            Assert.Equal(metadata.SequenceNr, success.Metadata.SequenceNr);
        }        
    }
}
