// -----------------------------------------------------------------------
//  <copyright file="ConfigExtensions.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using Akka.Persistence.Sql.Extensions;
using Xunit;

namespace Akka.Persistence.Sql.Hosting.Tests;

public static class ConfigExtensions
{
    public static void AssertType(this Configuration.Config actual, Configuration.Config expected, string key, Type? value = null)
    {
        Assert.True(expected.HasPath(key));
        Assert.True(actual.HasPath(key));
        if (value is not null)
            Assert.Equal(value, Type.GetType(actual.GetString(key)));
        else
            Assert.Equal(expected.GetString(key), actual.GetString(key));
    }
    
    public static void AssertString(this Configuration.Config actual, Configuration.Config expected, string key, string? value = null)
    {
        Assert.True(expected.HasPath(key));
        Assert.True(actual.HasPath(key));
        Assert.Equal(value ?? expected.GetString(key), actual.GetString(key));
    }

    public static void AssertInt(this Configuration.Config actual, Configuration.Config expected, string key, int? value = null)
    {
        Assert.True(expected.HasPath(key));
        Assert.True(actual.HasPath(key));
        Assert.Equal(value ?? expected.GetInt(key), actual.GetInt(key));
    }

    public static void AssertBool(this Configuration.Config actual, Configuration.Config expected, string key, bool? value = null)
    {
        Assert.True(expected.HasPath(key));
        Assert.True(actual.HasPath(key));
        Assert.Equal(value ?? expected.GetBoolean(key), actual.GetBoolean(key));
    }

    public static void AssertTimeSpan(this Configuration.Config actual, Configuration.Config expected, string key, TimeSpan? value = null)
    {
        Assert.True(expected.HasPath(key));
        Assert.True(actual.HasPath(key));
        Assert.Equal(value ?? expected.GetTimeSpan(key), actual.GetTimeSpan(key));
    }
    
    public static void AssertIsolationLevel(this Configuration.Config actual, Configuration.Config expected, string key)
    {
        Assert.True(expected.HasPath(key));
        Assert.True(actual.HasPath(key));
        Assert.Equal(expected.GetIsolationLevel(key), actual.GetIsolationLevel(key));
    }
    
    public static void AssertMappingEquals(this Configuration.Config actual, Configuration.Config expected, string key)
    {
        var actualMapConfig = actual.GetConfig(key);
        var expectedMapConfig = expected.GetConfig(key);
        
        actualMapConfig.AssertString(expectedMapConfig, "schema-name");

        var actualJournalConfig = actualMapConfig.GetConfig("journal");
        Assert.NotNull(actualJournalConfig);
        var expectedJournalConfig = expectedMapConfig.GetConfig("journal");
        Assert.NotNull(expectedJournalConfig);
        
        actualJournalConfig.AssertBool(expectedJournalConfig, "use-writer-uuid-column");
        actualJournalConfig.AssertString(expectedJournalConfig, "table-name");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.ordering");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.deleted");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.persistence-id");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.sequence-number");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.created");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.tags");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.message");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.identifier");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.manifest");
        actualJournalConfig.AssertString(expectedJournalConfig, "columns.writer-uuid");
     
        var actualMetaConfig = actualMapConfig.GetConfig("metadata");
        Assert.NotNull(actualMetaConfig);
        var expectedMetaConfig = expectedMapConfig.GetConfig("metadata");
        Assert.NotNull(expectedMetaConfig);

        actualMetaConfig.AssertString(expectedMetaConfig, "table-name");
        actualMetaConfig.AssertString(expectedMetaConfig, "columns.persistence-id");
        actualMetaConfig.AssertString(expectedMetaConfig, "columns.sequence-number");
        
        var actualTagConfig = actualMapConfig.GetConfig("tag");
        Assert.NotNull(actualTagConfig);
        var expectedTagConfig = expectedMapConfig.GetConfig("tag");
        Assert.NotNull(expectedTagConfig);

        actualTagConfig.AssertString(expectedTagConfig, "table-name");
        actualTagConfig.AssertString(expectedTagConfig, "columns.ordering-id");
        actualTagConfig.AssertString(expectedTagConfig, "columns.tag-value");
        actualTagConfig.AssertString(expectedTagConfig, "columns.persistence-id");
        actualTagConfig.AssertString(expectedTagConfig, "columns.sequence-nr");
    }
    
}
