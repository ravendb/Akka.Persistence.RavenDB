using System.ComponentModel;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Akka.Hosting;
using Akka.Persistence.Hosting;
using Raven.Client.Documents.Conventions;

namespace Akka.Persistence.RavenDb.Hosting
{
    public static class AkkaPersistenceRavenDbHostingExtensions
    {
        /// <summary>
        ///     Adds Akka.Persistence.RavenDb support to this <see cref="ActorSystem"/>.
        /// </summary>
        /// <param name="builder">
        ///     The builder instance being configured.
        /// </param>
        /// <param name="urls">
        ///     An array of server urls where the RavenDb database is stored
        /// </param>
        /// <param name="autoInitialize">
        ///     <para>
        ///         Should the RavenDb database be created automatically.
        ///         If the database already exists, will do nothing.
        ///     </para>
        ///     <i>Default</i>: <c>true</c>
        /// </param>
        /// <param name="databaseName">
        ///     The name of the database where the persistence data should be stored
        /// </param>
        /// <param name="certificatePath">
        ///     Path to the client certificate of the secure RavenDB database.
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="certificatePassword">
        ///     Password of the certificate.
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="modifyDocumentConventions">
        ///     Allow to configure Conventions for the RavenDB client.
        ///     Conventions set here take precedence over other options in this class.
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="mode">
        ///     <para>
        ///         Determines which settings should be added by this method call.
        ///     </para>
        ///     <i>Default</i>: <see cref="PersistenceMode.Both"/>
        /// </param>
        /// <param name="journalBuilder">
        ///     <para>
        ///         An <see cref="Action{T}"/> used to configure an <see cref="AkkaPersistenceJournalBuilder"/> instance.
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="pluginIdentifier">
        ///     <para>
        ///         The configuration identifier for the plugins
        ///     </para>
        ///     <i>Default</i>: <c>"ravendb"</c>
        /// </param>
        /// <param name="isDefaultPlugin">
        ///     <para>
        ///         A <c>bool</c> flag to set the plugin as the default persistence plugin for the <see cref="ActorSystem"/>
        ///     </para>
        ///     <b>Default</b>: <c>true</c>
        /// </param>
        /// <param name="snapshotBuilder">
        ///     <para>
        ///         An <see cref="Action{T}"/> used to configure an <see cref="AkkaPersistenceSnapshotBuilder"/> instance,
        ///         for example to add a health check.
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <returns>
        ///     The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.
        /// </returns>
        /// <exception cref="ArgumentOutOfRangeException">
        ///     Thrown when <see cref="journalBuilder"/> is set and <see cref="mode"/> is set to
        ///     <see cref="PersistenceMode.SnapshotStore"/>, or when <see cref="snapshotBuilder"/> is set and
        ///     <see cref="mode"/> is set to <see cref="PersistenceMode.Journal"/>
        /// </exception>
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            string[] urls,
            string databaseName,
            string certificatePath,
            string certificatePassword = null,
            Action<DocumentConventions>? modifyDocumentConventions = null,
            PersistenceMode mode = PersistenceMode.Both,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder = null,
            bool autoInitialize = true,
            string pluginIdentifier = "ravendb",
            bool isDefaultPlugin = true,
            Action<AkkaPersistenceSnapshotBuilder>? snapshotBuilder = null)
        {
            if (mode == PersistenceMode.SnapshotStore && journalBuilder is { })
                throw new Exception($"{nameof(journalBuilder)} can only be set when {nameof(mode)} is set to either {PersistenceMode.Both} or {PersistenceMode.Journal}");

            if (mode == PersistenceMode.Journal && snapshotBuilder is { })
                throw new Exception($"{nameof(snapshotBuilder)} can only be set when {nameof(mode)} is set to either {PersistenceMode.Both} or {PersistenceMode.SnapshotStore}");

            var journalOpt = new RavenDbJournalOptions(isDefaultPlugin, pluginIdentifier)
            {
                Urls = urls,
                Name = databaseName,
                CertificatePath = certificatePath,
                ModifyDocumentConventions = modifyDocumentConventions,
                AutoInitialize = autoInitialize,
            };

            var snapshotOpt = new RavenDbSnapshotOptions(isDefaultPlugin, pluginIdentifier)
            {
                Urls = urls,
                Name = databaseName,
                CertificatePath = certificatePath,
                ModifyDocumentConventions = modifyDocumentConventions,
                AutoInitialize = autoInitialize,
            };
            
            if (string.IsNullOrEmpty(certificatePassword) == false)
                Environment.SetEnvironmentVariable(RavenDbConfiguration.CertificatePasswordVariable, certificatePassword);

            return mode switch
            {
                PersistenceMode.Journal => AddRavenDbJournal(builder, journalOpt, journalBuilder),
                PersistenceMode.SnapshotStore => AddRavenDbSnapshotStore(builder, snapshotOpt, snapshotBuilder),
                PersistenceMode.Both => AddRavenDbSnapshotStore(AddRavenDbJournal(builder, journalOpt, journalBuilder), snapshotOpt, snapshotBuilder),
                _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Invalid PersistenceMode defined.")
            };
        }

        ///<inheritdoc cref="WithRavenDbPersistence(AkkaConfigurationBuilder, string[], string, string, string,Action{DocumentConventions}, PersistenceMode,Action{AkkaPersistenceJournalBuilder},bool,string,bool,Action{AkkaPersistenceSnapshotBuilder})"/>
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            string[] urls,
            string databaseName,
            X509Certificate2 certificate,
            Action<DocumentConventions>? modifyDocumentConventions = null,
            PersistenceMode mode = PersistenceMode.Both,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder = null,
            bool autoInitialize = true,
            string pluginIdentifier = "ravendb",
            bool isDefaultPlugin = true,
            Action<AkkaPersistenceSnapshotBuilder>? snapshotBuilder = null)
        {
            if (mode == PersistenceMode.SnapshotStore && journalBuilder is { })
                throw new Exception($"{nameof(journalBuilder)} can only be set when {nameof(mode)} is set to either {PersistenceMode.Both} or {PersistenceMode.Journal}");
            
            if (mode == PersistenceMode.Journal && snapshotBuilder is { })
                throw new Exception($"{nameof(snapshotBuilder)} can only be set when {nameof(mode)} is set to either {PersistenceMode.Both} or {PersistenceMode.SnapshotStore}");

            var journalOpt = new RavenDbJournalOptions(isDefaultPlugin, pluginIdentifier)
            {
                Urls = urls,
                Name = databaseName,
                Certificate = certificate,
                ModifyDocumentConventions = modifyDocumentConventions,
                AutoInitialize = autoInitialize,
            };

            var snapshotOpt = new RavenDbSnapshotOptions(isDefaultPlugin, pluginIdentifier)
            {
                Urls = urls,
                Name = databaseName,
                Certificate = certificate,
                ModifyDocumentConventions = modifyDocumentConventions,
                AutoInitialize = autoInitialize,
            };

            return mode switch
            {
                PersistenceMode.Journal => AddRavenDbJournal(builder, journalOpt, journalBuilder),
                PersistenceMode.SnapshotStore => AddRavenDbSnapshotStore(builder, snapshotOpt, snapshotBuilder),
                PersistenceMode.Both => AddRavenDbSnapshotStore(AddRavenDbJournal(builder, journalOpt, journalBuilder), snapshotOpt, snapshotBuilder),
                _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Invalid PersistenceMode defined.")
            };
        }

        ///<inheritdoc cref="WithRavenDbPersistence(AkkaConfigurationBuilder, string[], string, string, string,Action{DocumentConventions}, PersistenceMode,Action{AkkaPersistenceJournalBuilder},bool,string,bool,Action{AkkaPersistenceSnapshotBuilder})"/>
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            string[] urls,
            string databaseName,
            Action<DocumentConventions>? modifyDocumentConventions = null,
            PersistenceMode mode = PersistenceMode.Both,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder = null,
            bool autoInitialize = true,
            string pluginIdentifier = "ravendb",
            bool isDefaultPlugin = true,
            Action<AkkaPersistenceSnapshotBuilder>? snapshotBuilder = null)
        {
            return WithRavenDbPersistence(builder, urls, databaseName, certificate: null, modifyDocumentConventions, mode, journalBuilder,
                autoInitialize, pluginIdentifier, isDefaultPlugin, snapshotBuilder);
        }

        /// <summary>
        ///     Adds Akka.Persistence.RavenDb support to this <see cref="ActorSystem"/>. At least one of the
        ///     configurator delegate needs to be populated else this method will throw an exception.
        /// </summary>
        /// <param name="builder">
        ///     The builder instance being configured.
        /// </param>
        /// <param name="journalOptionConfigurator">
        ///     <para>
        ///         An <see cref="Action{T}"/> that modifies an instance of <see cref="RavenDbJournalOptions"/>,
        ///         used to configure the journal plugin
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="snapshotOptionConfigurator">
        ///     <para>
        ///         An <see cref="Action{T}"/> that modifies an instance of <see cref="RavenDbSnapshotOptions"/>,
        ///         used to configure the snapshot store plugin
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="isDefaultPlugin">
        ///     <para>
        ///         A <c>bool</c> flag to set the plugin as the default persistence plugin for the <see cref="ActorSystem"/>
        ///     </para>
        ///     <b>Default</b>: <c>true</c>
        /// </param>
        /// <param name="journalBuilder">
        ///     <para>
        ///         An <see cref="Action{T}"/> used to configure an <see cref="AkkaPersistenceJournalBuilder"/> instance.
        ///         Ignored when <paramref name="journalOptionConfigurator"/> is null.
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="snapshotBuilder">
        ///     <para>
        ///         An <see cref="Action{T}"/> used to configure an <see cref="AkkaPersistenceSnapshotBuilder"/> instance,
        ///         for example to add a health check. Ignored when <paramref name="snapshotOptionConfigurator"/> is null.
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <returns>
        ///     The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.
        /// </returns>
        /// <exception cref="ArgumentException">
        ///     Thrown when both <paramref name="journalOptionConfigurator"/> and <paramref name="snapshotOptionConfigurator"/> are null.
        /// </exception>
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            Action<RavenDbJournalOptions>? journalOptionConfigurator = null,
            Action<RavenDbSnapshotOptions>? snapshotOptionConfigurator = null,
            bool isDefaultPlugin = true,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder = null,
            Action<AkkaPersistenceSnapshotBuilder>? snapshotBuilder = null)
        {
            if (journalOptionConfigurator is null && snapshotOptionConfigurator is null)
                throw new ArgumentException($"{nameof(journalOptionConfigurator)} and {nameof(snapshotOptionConfigurator)} could not both be null");

            RavenDbJournalOptions? journalOptions = null;
            if (journalOptionConfigurator is { })
            {
                journalOptions = new RavenDbJournalOptions(isDefaultPlugin);
                journalOptionConfigurator(journalOptions);
            }

            RavenDbSnapshotOptions? snapshotOptions = null;
            if (snapshotOptionConfigurator is { })
            {
                snapshotOptions = new RavenDbSnapshotOptions(isDefaultPlugin);
                snapshotOptionConfigurator(snapshotOptions);
            }

            return builder.WithRavenDbPersistence(journalOptions, snapshotOptions, journalBuilder, snapshotBuilder);
        }

        /// <summary>
        ///     Adds Akka.Persistence.RavenDb support to this <see cref="ActorSystem"/>. At least one of the options
        ///     have to be populated else this method will throw an exception.
        /// </summary>
        /// <param name="builder">
        ///     The builder instance being configured.
        /// </param>
        /// <param name="journalOptions">
        ///     <para>
        ///         An instance of <see cref="RavenDbJournalOptions"/>, used to configure the journal plugin
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="snapshotOptions">
        ///     <para>
        ///         An instance of <see cref="RavenDbSnapshotOptions"/>, used to configure the snapshot store plugin
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="journalBuilder">
        ///     <para>
        ///         An <see cref="Action{T}"/> used to configure an <see cref="AkkaPersistenceJournalBuilder"/> instance.
        ///         Ignored when <paramref name="journalOptions"/> is null.
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <param name="snapshotBuilder">
        ///     <para>
        ///         An <see cref="Action{T}"/> used to configure an <see cref="AkkaPersistenceSnapshotBuilder"/> instance,
        ///         for example to add a health check. Ignored when <paramref name="snapshotOptions"/> is null.
        ///     </para>
        ///     <i>Default</i>: <c>null</c>
        /// </param>
        /// <returns>
        ///     The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.
        /// </returns>
        /// <exception cref="ArgumentException">
        ///     Thrown when both <paramref name="journalOptions"/> and <paramref name="snapshotOptions"/> are null.
        /// </exception>
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            RavenDbJournalOptions? journalOptions = null,
            RavenDbSnapshotOptions? snapshotOptions = null,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder = null,
            Action<AkkaPersistenceSnapshotBuilder>? snapshotBuilder = null)
        {
            if (journalOptions is null && snapshotOptions is null)
                throw new ArgumentException($"{nameof(journalOptions)} and {nameof(snapshotOptions)} could not both be null");

            return (journalOptions, snapshotOptions) switch
            {
                (null, null) =>
                    throw new ArgumentException($"{nameof(journalOptions)} and {nameof(snapshotOptions)} could not both be null"),

                (_, null) =>
                    AddRavenDbJournal(builder, journalOptions, journalBuilder),

                (null, _) =>
                    AddRavenDbSnapshotStore(builder, snapshotOptions, snapshotBuilder),

                (_, _) =>
                    AddRavenDbSnapshotStore(AddRavenDbJournal(builder, journalOptions, journalBuilder), snapshotOptions, snapshotBuilder)
            };
        }

        /// <summary>
        ///     Add an RavenDB journal Akka.Persistence implementations for a given <see cref="ActorSystem"/>.
        /// </summary>
        /// <param name="builder">
        ///     The <see cref="AkkaConfigurationBuilder"/> builder instance being configured.
        /// </param>
        /// <param name="options">
        ///     An <see cref="RavenDbJournalOptions"/> instance that will be used to set up
        ///     the RavenDb journal.
        /// </param>
        /// <returns>
        ///     The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.
        /// </returns>
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            RavenDbJournalOptions options)
            => AddRavenDbJournal(builder, options, journalBuilder: null);

        private static AkkaConfigurationBuilder AddRavenDbJournal(
            AkkaConfigurationBuilder builder,
            RavenDbJournalOptions options,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder)
        {
            if (options is null)
                throw new ArgumentNullException(nameof(options));

            // Adds the journal HOCON and registers the event adapters configured by journalBuilder
            builder.WithJournal(options, journalBuilder);
            options.Apply(builder);

            // Need to add persistence default settings to make sure that persistence message serializer is loaded properly
            builder.AddHocon(RavenDbPersistence.DefaultConfiguration(), HoconAddMode.Append);

            return builder;
        }

        /// <summary>
        ///     Add an RavenDB snapshot store Akka.Persistence implementations for a given <see cref="ActorSystem"/>.
        /// </summary>
        /// <param name="builder">
        ///     The <see cref="AkkaConfigurationBuilder"/> builder instance being configured.
        /// </param>
        /// <param name="options">
        ///     An <see cref="RavenDbSnapshotOptions"/> instance that will be used to set up
        ///     the RavenDb snapshot store.
        /// </param>
        /// <returns>
        ///     The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.
        /// </returns>
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            RavenDbSnapshotOptions options)
            => AddRavenDbSnapshotStore(builder, options, snapshotBuilder: null);

        private static AkkaConfigurationBuilder AddRavenDbSnapshotStore(
            AkkaConfigurationBuilder builder,
            RavenDbSnapshotOptions options,
            Action<AkkaPersistenceSnapshotBuilder>? snapshotBuilder)
        {
            if (options is null)
                throw new ArgumentNullException(nameof(options));

            // Adds the snapshot store HOCON and registers the health checks configured by snapshotBuilder
            builder.WithSnapshot(options, snapshotBuilder);
            options.Apply(builder);

            // Need to add persistence default settings to make sure that persistence message serializer is loaded properly
            builder.AddHocon(RavenDbPersistence.DefaultConfiguration(), HoconAddMode.Append);

            return builder;
        }

        // The overloads below keep the signatures without snapshotBuilder, so assemblies compiled against earlier versions
        // still find them. A source call that passes every one of their parameters also binds here: it still works, with
        // an Obsolete warning that says how to move to the overloads above.

        [Obsolete("Kept for binary compatibility. Pass snapshotBuilder (null for none) to use the current overload.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            string[] urls,
            string databaseName,
            string certificatePath,
            string certificatePassword,
            Action<DocumentConventions>? modifyDocumentConventions,
            PersistenceMode mode,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder,
            bool autoInitialize,
            string pluginIdentifier,
            bool isDefaultPlugin)
            => WithRavenDbPersistence(builder, urls, databaseName, certificatePath, certificatePassword, modifyDocumentConventions, mode,
                journalBuilder, autoInitialize, pluginIdentifier, isDefaultPlugin, snapshotBuilder: null);

        [Obsolete("Kept for binary compatibility. Pass snapshotBuilder (null for none) to use the current overload.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            string[] urls,
            string databaseName,
            X509Certificate2 certificate,
            Action<DocumentConventions>? modifyDocumentConventions,
            PersistenceMode mode,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder,
            bool autoInitialize,
            string pluginIdentifier,
            bool isDefaultPlugin)
            => WithRavenDbPersistence(builder, urls, databaseName, certificate, modifyDocumentConventions, mode,
                journalBuilder, autoInitialize, pluginIdentifier, isDefaultPlugin, snapshotBuilder: null);

        [Obsolete("Kept for binary compatibility. Pass snapshotBuilder (null for none) to use the current overload.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            string[] urls,
            string databaseName,
            Action<DocumentConventions>? modifyDocumentConventions,
            PersistenceMode mode,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder,
            bool autoInitialize,
            string pluginIdentifier,
            bool isDefaultPlugin)
            => WithRavenDbPersistence(builder, urls, databaseName, modifyDocumentConventions, mode,
                journalBuilder, autoInitialize, pluginIdentifier, isDefaultPlugin, snapshotBuilder: null);

        [Obsolete("Kept for binary compatibility. Pass snapshotBuilder (null for none) to use the current overload.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            RavenDbJournalOptions? journalOptions,
            RavenDbSnapshotOptions? snapshotOptions,
            Action<AkkaPersistenceJournalBuilder>? journalBuilder)
            => WithRavenDbPersistence(builder, journalOptions, snapshotOptions, journalBuilder, snapshotBuilder: null);

        [Obsolete("Kept for binary compatibility. Pass snapshotBuilder (null for none) to use the current overload.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static AkkaConfigurationBuilder WithRavenDbPersistence(
            this AkkaConfigurationBuilder builder,
            Action<RavenDbJournalOptions>? journalOptionConfigurator,
            Action<RavenDbSnapshotOptions>? snapshotOptionConfigurator,
            bool isDefaultPlugin)
            => WithRavenDbPersistence(builder, journalOptionConfigurator, snapshotOptionConfigurator, isDefaultPlugin,
                journalBuilder: null, snapshotBuilder: null);
    }
}
