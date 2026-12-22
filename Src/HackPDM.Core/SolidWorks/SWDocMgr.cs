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
	private static readonly SwFileReader s_previewReader = new();
	private readonly Lock _comGate = new();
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
				SwDMApplication? app = CreateComApplication( strLicenseKey );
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
		SwDMClassFactory? swClassFact = null;
		try {
			swClassFact = new SwDMClassFactory();
			return swClassFact.GetApplication( strLicenseKey );
		} finally {
			ReleaseComObject( swClassFact );
		}
	}

	/// <summary>Lists the non-virtual external references of a document through the Document Manager (<c>GetAllExternalReferences4</c>).</summary>
	public List<string[]>? GetDependencies( string fileName, bool deep = false, bool noInterrupt = false )
	{
		lock( this._comGate ) {
			SwDMDocument? rawDoc = null;
			SwDMSearchOption? swSearchOpt = null;
			try {
				if( !this.TryOpenDocument( fileName, noInterrupt, out _, out rawDoc ) ) {
					return null;
				}
				if( rawDoc is not SwDMDocument19 swDoc ) {
					return !noInterrupt ? throw new InvalidOperationException( "Failed to open solidworks file: " + fileName ) : null;
				}

				swSearchOpt = this.Started.GetSearchOptionObject();
				object? rawDepends = swDoc.GetAllExternalReferences4( swSearchOpt, out _, out object? oIsVirtual, out _ );
				return ExtractDependencies( rawDepends, oIsVirtual );
			} catch( Exception ex ) when( noInterrupt && ex is COMException or InvalidCastException ) {
				HackLogger.Debug( nameof( SwDocMgr ), $"Could not read SolidWorks dependencies for '{fileName}': {ex.Message}", ex );
				return null;
			} finally {
				ReleaseComObject( swSearchOpt );
				CloseAndReleaseDocument( rawDoc, fileName );
			}
		}
	}

	/// <summary>Reads file-level and per-configuration custom properties through the Document Manager.</summary>
	public List<Tuple<string, string, string, object>>? GetProperties( string fileName )
	{
		lock( this._comGate ) {
			if( !this.TryOpenDocument( fileName, noInterrupt: false, out SwDmDocumentType swDocType, out SwDMDocument? swDoc ) ) {
				return null;
			}

			List<Tuple<string, string, string, object>> lstProps = [];
			SwDMConfigurationMgr? swCfgMgr = null;
			try {
				AddCustomProperties( lstProps, "", swDoc!.GetCustomPropertyNames(), swDoc.GetCustomProperty );
				if( swDocType == SwDmDocumentType.swDmDocumentDrawing ) {
					return lstProps;
				}

				swCfgMgr = swDoc.ConfigurationManager;
				if( swCfgMgr is not null ) {
					foreach( string strConfigName in AsStrings( swCfgMgr.GetConfigurationNames() ) ) {
						SwDMConfiguration? swCfg = null;
						try {
							swCfg = swCfgMgr.GetConfigurationByName( strConfigName ) as SwDMConfiguration;
							if( swCfg is not null ) {
								AddCustomProperties( lstProps, strConfigName, swCfg.GetCustomPropertyNames(), swCfg.GetCustomProperty );
							}
						} finally {
							ReleaseComObject( swCfg );
						}
					}
				}
				return lstProps;
			} finally {
				ReleaseComObject( swCfgMgr );
				CloseAndReleaseDocument( swDoc, fileName );
			}
		}
	}

	/// <summary>Reads the saved preview straight from the file through <see cref="SwFileReader"/>; needs no Document Manager call.</summary>
	/// <param name="fileName">Path of the SolidWorks file.</param>
	/// <returns>The preview as PNG bytes, or null when there is none or the file can't be read.</returns>
	public byte[]? GetPreviewPng( string fileName )
	{
		return s_previewReader.GetPreviewPng( fileName );
	}

	// Open & COM cleanup helpers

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
			CloseAndReleaseDocument( rawDoc, fileName );
			if( !noInterrupt ) {
				throw new InvalidOperationException( "Failed to open solidworks file: " + fileName );
			}
			return false;
		}

		doc = rawDoc;
		return true;
	}

	private static void CloseAndReleaseDocument( SwDMDocument? doc, string fileName )
	{
		if( doc is null ) {
			return;
		}
		try {
			doc.CloseDoc();
		} catch( Exception ex ) when( ex is COMException or InvalidComObjectException ) {
			HackLogger.Warn( nameof( SwDocMgr ), $"Could not close SolidWorks document '{fileName}': {ex.Message}", ex );
		} finally {
			ReleaseComObject( doc );
		}
	}

	private static void ReleaseComObject<T>( T? comObject ) where T : class
	{
		if( comObject is null || !OperatingSystem.IsWindows() || !Marshal.IsComObject( comObject ) ) {
			return;
		}
		try {
			_ = Marshal.ReleaseComObject( comObject );
		} catch( Exception ex ) when( ex is COMException or InvalidComObjectException or ArgumentException ) {
			HackLogger.Debug( nameof( SwDocMgr ), $"Could not release COM object '{typeof( T ).Name}': {ex.Message}", ex );
		}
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
			return ("", "");
		}
		string? text = Convert.ToString( value, CultureInfo.InvariantCulture );
		return type switch {
			SwDmCustomInfoType.swDmCustomInfoDate => value is DateTime dt
				? ("date", dt)
				: DateTime.TryParse( text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed )
					? ("date", parsed)
					: ("", value),
			SwDmCustomInfoType.swDmCustomInfoNumber => decimal.TryParse(
				text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal dec )
				? ("number", dec)
				: ("", value),
			SwDmCustomInfoType.swDmCustomInfoText => ("text", text ?? ""),
			SwDmCustomInfoType.swDmCustomInfoYesOrNo => (
				"yesno",
				value is bool b ? b : string.Equals( text, "Yes", StringComparison.OrdinalIgnoreCase )),
			_ => ("", value),
		};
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
		} catch( Exception ex ) when( ex is FormatException or InvalidCastException or OverflowException ) {
			return false;
		}
	}
}