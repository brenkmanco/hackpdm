using System.Globalization;
#if HAS_SWDOCMGR
using System.Runtime.InteropServices;

using HackPDM.Core.Configuration;

using SolidWorks.Interop.swdocumentmgr;
#endif

namespace HackPDM.Core.SolidWorks;

/// <summary>Windows only: reads SolidWorks files through the licensed SolidWorks Document Manager (COM).</summary>
#if HAS_SWDOCMGR
public class SwDocMgr : ISwDocumentReader
#else
public class SwDocMgr
#endif
{
#if HAS_SWDOCMGR
	private static readonly Lock s_appGate = new();
	private static SwDMApplication? s_swDocMgr;
	private static Func<string, SwDMApplication?> s_applicationFactory = CreateComApplication;
	private static readonly SwFileReader s_previewReader = new();
	private readonly SwDMApplication? _swDocMgr;

	/// <summary>Starts the SolidWorks Document Manager with a licence key and stores it for this instance and <see cref="GetApplication"/>.</summary>
	public SwDocMgr( string strLicenseKey )
	{
		lock( s_appGate ) {
			s_swDocMgr = null;
			try {
				if( !OperatingSystem.IsWindows() || string.IsNullOrEmpty( strLicenseKey ) ) {
					return;
				}
				SwDMApplication? app = s_applicationFactory( strLicenseKey );
				this._swDocMgr = app;
				s_swDocMgr = app;
			} catch( Exception ex ) {
				s_swDocMgr = null;
				HackLogger.Debug( nameof( SwDocMgr ), $"Could not initialize SolidWorks Document Manager: {ex.Message}", ex );
			}
		}
	}

	internal bool IsInitialized => this._swDocMgr is not null;

	/// <summary>Returns the Document Manager application created by the last <see cref="SwDocMgr(string)"/> call.</summary>
	/// <returns>The shared application, or null when none could be created (wrong licence key, Document Manager not installed, not Windows).</returns>
	public static SwDMApplication? GetApplication()
	{
		lock( s_appGate ) {
			return s_swDocMgr;
		}
	}

	internal static void ClearCachedApplication()
	{
		lock( s_appGate ) {
			s_swDocMgr = null;
		}
	}

	private static SwDMApplication? CreateComApplication( string strLicenseKey )
	{
		SwDMClassFactory swClassFact = new();
		return swClassFact.GetApplication( strLicenseKey );
	}

	internal static IDisposable? TryUseTestApplicationFactory( Func<string, bool> shouldSucceed )
	{
		ArgumentNullException.ThrowIfNull( shouldSucceed );
		lock( s_appGate ) {
			Func<string, SwDMApplication?> previousFactory = s_applicationFactory;
			SwDMApplication? previousApp = s_swDocMgr;
			s_applicationFactory = key => shouldSucceed( key )
				? System.Reflection.DispatchProxy.Create<SwDMApplication, TestSwDmAppProxy>()
				: throw new COMException( "Invalid SolidWorks Document Manager license key." );
			return new TestFactoryScope( previousFactory, previousApp );
		}
	}

	internal static bool HasCachedApplication => GetApplication() is not null;

	private sealed class TestFactoryScope( Func<string, SwDMApplication?> previousFactory, SwDMApplication? previousApp ) : IDisposable
	{
		public void Dispose()
		{
			lock( s_appGate ) {
				s_applicationFactory = previousFactory;
				s_swDocMgr = previousApp;
			}
		}
	}

	public class TestSwDmAppProxy : System.Reflection.DispatchProxy
	{
		protected override object? Invoke( System.Reflection.MethodInfo? targetMethod, object?[]? args )
		{
			return null;
		}
	}

	/// <summary>Lists the non-virtual external references of a document through the Document Manager (<c>GetAllExternalReferences4</c>).</summary>
	public List<string[]>? GetDependencies( string fileName, bool deep = false, bool noInterrupt = false )
	{
		SwDMDocument? rawDoc = null;
		try {
			if( !this.TryOpenDocument( fileName, noInterrupt, out _, out rawDoc ) ) {
				return null;
			}
			if( rawDoc is not SwDMDocument19 swDoc ) {
				return !noInterrupt ? throw new Exception( "Failed to open solidworks file: " + fileName ) : null;
			}

			SwDMSearchOption swSearchOpt = this.Started.GetSearchOptionObject();
			object? rawDepends = swDoc.GetAllExternalReferences4( swSearchOpt, out _, out object? oIsVirtual, out _ );
			return ExtractDependencies( rawDepends, oIsVirtual );
		} catch( Exception ex ) when( noInterrupt && ex is COMException or InvalidCastException ) {
			HackLogger.Debug( nameof( SwDocMgr ), $"Could not read SolidWorks dependencies for '{fileName}': {ex.Message}", ex );
			return null;
		} finally {
			rawDoc?.CloseDoc();
		}
	}

	/// <summary>Reads file-level and per-configuration custom properties through the Document Manager.</summary>
	public List<Tuple<string, string, string, object>>? GetProperties( string fileName )
	{
		if( !this.TryOpenDocument( fileName, noInterrupt: false, out SwDmDocumentType swDocType, out SwDMDocument? swDoc ) ) {
			return null;
		}

		List<Tuple<string, string, string, object>> lstProps = [];
		try {
			AddCustomProperties( lstProps, "", swDoc!.GetCustomPropertyNames(), swDoc.GetCustomProperty );
			if( swDocType == SwDmDocumentType.swDmDocumentDrawing ) {
				return lstProps;
			}

			if( swDoc.ConfigurationManager is { } swCfgMgr ) {
				foreach( string strConfigName in AsStrings( swCfgMgr.GetConfigurationNames() ) ) {
					if( swCfgMgr.GetConfigurationByName( strConfigName ) is SwDMConfiguration swCfg ) {
						AddCustomProperties( lstProps, strConfigName, swCfg.GetCustomPropertyNames(), swCfg.GetCustomProperty );
					}
				}
			}
			return lstProps;
		} finally {
			swDoc?.CloseDoc();
		}
	}

	/// <summary>Reads the saved preview straight from the file through <see cref="SwFileReader"/>; needs no Document Manager call.</summary>
	/// <param name="fileName">Path of the SolidWorks file.</param>
	/// <returns>The preview as PNG bytes, or null when there is none or the file can't be read.</returns>
	public byte[]? GetPreviewPng( string fileName )
	{
		return s_previewReader.GetPreviewPng( fileName );
	}

	// Open helper

	private SwDMApplication Started
		=> this._swDocMgr ?? throw new InvalidOperationException( "The SolidWorks Document Manager was not started." );

	private bool TryOpenDocument( string fileName, bool noInterrupt, out SwDmDocumentType docType, out SwDMDocument? doc )
	{
		doc = null;
		docType = SwDocumentTypes.Of( fileName );
		if( docType == SwDmDocumentType.swDmDocumentUnknown ) {
			return false;
		}

		SwDMDocument? rawDoc = this.Started.GetDocument( fileName, docType, true, out SwDmDocumentOpenError nRetVal );
		if( SwDmDocumentOpenError.swDmDocumentOpenErrorNone != nRetVal || rawDoc is null ) {
			rawDoc?.CloseDoc();
			if( !noInterrupt ) {
				throw new Exception( "Failed to open solidworks file: " + fileName );
			}
			return false;
		}

		doc = rawDoc;
		return true;
	}

	private delegate object PropertyGetter( string name, out SwDmCustomInfoType type );

	private static void AddCustomProperties(
		List<Tuple<string, string, string, object>> target,
		string configName,
		object? rawNames,
		PropertyGetter getProperty )
	{
		foreach( string propName in AsStrings( rawNames ) ) {
			object rawValue = getProperty( propName, out SwDmCustomInfoType propType );
			(string typeName, object value) = MapProperty( propType, rawValue );
			target.Add( Tuple.Create( configName, propName, typeName, value ) );
		}
	}

	private static (string Type, object Value) MapProperty( SwDmCustomInfoType type, object? value )
	{
		if( value is null ) {
			return ( "", "" );
		}
		string? text = Convert.ToString( value, CultureInfo.InvariantCulture );
		return type switch {
			SwDmCustomInfoType.swDmCustomInfoDate => value is DateTime dt
				? ( "date", dt )
				: DateTime.TryParse( text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed )
					? ( "date", parsed )
					: ( "", value ),
			SwDmCustomInfoType.swDmCustomInfoNumber => decimal.TryParse(
				text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal dec )
				? ( "number", dec )
				: ( "", value ),
			SwDmCustomInfoType.swDmCustomInfoText => ( "text", text ?? "" ),
			SwDmCustomInfoType.swDmCustomInfoYesOrNo => (
				"yesno",
				value is bool b ? b : string.Equals( text, "Yes", StringComparison.OrdinalIgnoreCase ) ),
			_ => ( "", value ),
		};
	}
#else
	internal static bool HasCachedApplication => false;

	internal static IDisposable? TryUseTestApplicationFactory( Func<string, bool> shouldSucceed )
	{
		ArgumentNullException.ThrowIfNull( shouldSucceed );
		return null;
	}
#endif

	// Pure mapping & COM array helpers

	internal static List<string[]> ExtractDependencies( object? rawDepends, object? oIsVirtual )
	{
		List<string[]> listDepends = [];
		if( rawDepends is not Array depArray || depArray.Length == 0 ) {
			return listDepends;
		}

		listDepends.EnsureCapacity( depArray.Length );
		for( int i = 0; i < depArray.Length; i++ ) {
			if( IsVirtualAt( oIsVirtual, i ) ) {
				continue;
			}

			if( depArray.GetValue( i ) is string strFullName && strFullName.Length > 0 ) {
				listDepends.Add( [ SwReferenceResolver.FileName( strFullName ), strFullName ] );
			}
		}
		return listDepends;
	}

	internal static bool IsVirtualAt( object? oIsVirtual, int index )
	{
		if( index < 0 || oIsVirtual is null ) {
			return false;
		}
		if( oIsVirtual is bool[] bools ) {
			return index < bools.Length && bools[ index ];
		}
		if( oIsVirtual is short[] shorts ) {
			return index < shorts.Length && shorts[ index ] != 0;
		}
		return oIsVirtual is Array arr && index < arr.Length && arr.GetValue( index ) switch {
			bool b => b,
			IConvertible conv => SafeToBool( conv ),
			_ => false,
		};
	}

	internal static IEnumerable<string> AsStrings( object? value )
	{
		if( value is not Array arr ) {
			yield break;
		}
		for( int i = 0; i < arr.Length; i++ ) {
			if( arr.GetValue( i ) is string { Length: > 0 } s ) {
				yield return s;
			}
		}
	}

	private static bool SafeToBool( IConvertible conv )
	{
		try {
			return conv.ToBoolean( CultureInfo.InvariantCulture );
		} catch {
			return false;
		}
	}
}