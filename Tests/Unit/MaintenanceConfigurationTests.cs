using System.Globalization;
using Microsoft.Extensions.Hosting;
using MaintenanceProgram = BridgeBeats.Worker.Maintenance.Program;

namespace BridgeBeats.Tests.Unit;

/// <summary>Checks the cache retention and bootstrap interval accepted by the maintenance worker.</summary>
[TestClass]
public sealed class MaintenanceConfigurationTests {

    /// <summary>Without cache settings the worker retains entries for 30 days and bootstraps every 6 hours.</summary>
    [TestMethod]
    public void ValidateConfiguration_UnsetCacheSettings_UsesDefaults( ) {
        HostApplicationBuilder builder = CreateBuilder( );

        (_, _, _, _, int cacheDays, int bootstrapIntervalHours, _, _, _) = MaintenanceProgram.ValidateConfiguration( builder );

        Assert.AreEqual( 30, cacheDays );
        Assert.AreEqual( 6, bootstrapIntervalHours );
    }

    /// <summary>Intervals shorter than the minimum refresh window are accepted without rounding.</summary>
    /// <param name="cacheDays">The configured retention in days.</param>
    /// <param name="bootstrapIntervalHours">The interval between bootstrap passes in hours.</param>
    [TestMethod]
    [DataRow( 7, 6 )]
    [DataRow( 30, 6 )]
    [DataRow( 1, 9 )]
    [DataRow( 5, 47 )]
    public void ValidateConfiguration_BeforeMinimumRefreshThreshold_AcceptsInterval( int cacheDays, int bootstrapIntervalHours ) {
        HostApplicationBuilder builder = CreateBuilder( cacheDays, bootstrapIntervalHours );

        (_, _, _, _, int days, int hours, _, _, _) = MaintenanceProgram.ValidateConfiguration( builder );

        Assert.AreEqual( cacheDays, days );
        Assert.AreEqual( bootstrapIntervalHours, hours );
    }

    /// <summary>Nonpositive retention or bootstrap intervals fail startup and name the offending setting.</summary>
    /// <param name="cacheDays">The configured retention in days.</param>
    /// <param name="bootstrapIntervalHours">The interval between bootstrap passes in hours.</param>
    /// <param name="setting">The setting that must be corrected.</param>
    [TestMethod]
    [DataRow( 0, 6, "BridgeBeats:CacheDays" )]
    [DataRow( -1, 6, "BridgeBeats:CacheDays" )]
    [DataRow( 7, 0, "BridgeBeats:BootstrapIntervalHours" )]
    [DataRow( 7, -1, "BridgeBeats:BootstrapIntervalHours" )]
    public void ValidateConfiguration_NonpositiveSetting_RejectsValue( int cacheDays, int bootstrapIntervalHours, string setting ) {
        HostApplicationBuilder builder = CreateBuilder( cacheDays, bootstrapIntervalHours );

        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(
            ( ) => MaintenanceProgram.ValidateConfiguration( builder ) );

        Assert.Contains( setting, error.Message );
        Assert.Contains( "greater than zero", error.Message );
    }

    /// <summary>Bootstrap must run strictly before the 40% window closes, including at an exact hour boundary.</summary>
    /// <param name="cacheDays">The configured retention in days.</param>
    /// <param name="bootstrapIntervalHours">The interval between bootstrap passes in hours.</param>
    [TestMethod]
    [DataRow( 1, 10 )]
    [DataRow( 1, 12 )]
    [DataRow( 5, 48 )]
    public void ValidateConfiguration_AtOrAboveMinimumRefreshThreshold_RejectsInterval( int cacheDays, int bootstrapIntervalHours ) {
        HostApplicationBuilder builder = CreateBuilder( cacheDays, bootstrapIntervalHours );

        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(
            ( ) => MaintenanceProgram.ValidateConfiguration( builder ) );

        Assert.Contains( "BridgeBeats:BootstrapIntervalHours", error.Message );
        Assert.Contains( "BridgeBeats:CacheDays", error.Message );
        Assert.Contains( "40% minimum refresh threshold", error.Message );
    }

    /// <summary>Builds an isolated worker configuration without loading local settings or environment variables.</summary>
    /// <param name="cacheDays">The retention override, if any.</param>
    /// <param name="bootstrapIntervalHours">The bootstrap interval override, if any.</param>
    /// <returns>A host builder with the required ATProto credentials.</returns>
    private static HostApplicationBuilder CreateBuilder( int? cacheDays = null, int? bootstrapIntervalHours = null ) {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder( new HostApplicationBuilderSettings { DisableDefaults = true } );
        builder.Configuration["BridgeBeats:ATProtoIdentifier"] = "test@example.com";
        builder.Configuration["BridgeBeats:ATProtoPassword"] = "password";
        builder.Configuration["BridgeBeats:ATProtoUserDID"] = "did:plc:testuser123";
        if (cacheDays is int days) {
            builder.Configuration["BridgeBeats:CacheDays"] = days.ToString( CultureInfo.InvariantCulture );
        }
        if (bootstrapIntervalHours is int hours) {
            builder.Configuration["BridgeBeats:BootstrapIntervalHours"] = hours.ToString( CultureInfo.InvariantCulture );
        }
        return builder;
    }
}
