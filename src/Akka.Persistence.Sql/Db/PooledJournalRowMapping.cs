// -----------------------------------------------------------------------
//  <copyright file="PooledJournalRowMapping.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2023 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Akka.Persistence.Sql.Journal.Types;
using LinqToDB;
using LinqToDB.Mapping;
using LinqToDB.Metadata;

namespace Akka.Persistence.Sql.Db
{
    /// <summary>
    ///     Maps <see cref="PooledJournalRow" /> to the same table and columns as <see cref="JournalRow" />.
    ///     <para>
    ///         Not a fluent mapping, because LinqToDB copies the id of every mapping for each connection. The id of a
    ///         fluent mapping lists all its attributes, which would cost about 4 KB for every write, pooled or not.
    ///     </para>
    /// </summary>
    internal sealed class PooledJournalRowMapping : IMetadataReader
    {
        private readonly FluentMetadataReader _mapping;
        private readonly string _id;

        public PooledJournalRowMapping(EntityDescriptor journal)
        {
            var table = new TableAttribute(journal.Name.Name)
            {
                Schema = journal.Name.Schema,
                IsColumnAttributeRequired = true,
            };
            var columns = new Dictionary<MemberInfo, List<MappingAttribute>>();
            foreach (var column in journal.Columns)
            {
                var attribute = new ColumnAttribute(column.ColumnName)
                {
                    DataType = column.MemberName == nameof(PooledJournalRow.Message) ? DataType.VarBinary : column.DataType,
                    DbType = column.DbType,
                    IsIdentity = column.IsIdentity,
                    IsPrimaryKey = column.IsPrimaryKey,
                    CanBeNull = column.CanBeNull,
                };
                if (column.Length is { } length)
                    attribute.Length = length;

                columns.Add(typeof(PooledJournalRow).GetProperty(column.MemberName)!, [attribute]);
            }

            _mapping = new FluentMetadataReader(
                new Dictionary<Type, List<MappingAttribute>> { [typeof(PooledJournalRow)] = [table] },
                columns,
                []);

            // LinqToDB caches by this id, so it has to differ when the table or a column does
            _id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_mapping.GetObjectID())));
        }

        public string GetObjectID() => _id;

        public MappingAttribute[] GetAttributes(Type type) => _mapping.GetAttributes(type);

        public MappingAttribute[] GetAttributes(Type type, MemberInfo memberInfo) => _mapping.GetAttributes(type, memberInfo);

        public MemberInfo[] GetDynamicColumns(Type type) => _mapping.GetDynamicColumns(type);

        public IEnumerable<Type> GetRegisteredTypes() => _mapping.GetRegisteredTypes();
    }
}
