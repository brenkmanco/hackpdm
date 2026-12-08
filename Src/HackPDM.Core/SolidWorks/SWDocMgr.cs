using System.Globalization;
using System.Runtime.InteropServices;

using HackPDM.Core.Configuration;

using SolidWorks.Interop.swdocumentmgr;

namespace HackPDM.Core.SolidWorks;

/// <summary>Windows only: reads SolidWorks files through the licensed SolidWorks Document Manager (COM).</summary>
public class SwDocMgr : ISwDocumentReader
{
	private static SwDMApplication? _swDocMgr;
	private static readonly SwFileReader PreviewReader = new();

	/// <summary>Starts the SolidWorks Document Manager with a licence key and stores it for every instance.</summary>
	public SwDocMgr( string strLicenseKey )
	{
		try
		{
			if( !OperatingSystem.IsWindows() || string.IsNullOrEmpty( strLicenseKey ) )
				return;
			SwDMClassFactory swClassFact = new();
			_swDocMgr = swClassFact.GetApplication( strLicenseKey );
		}
		catch( Exception ex )
		{
			HackLogger.Debug( nameof( SwDocMgr ), $"Could not initialize SolidWorks Document Manager: {ex.Message}", ex );
		}
	}

	/// <summary>Returns the Document Manager application created by the last successful <see cref="SwDocMgr(string)"/> call.</summary>
	/// <returns>The shared application, or null when none could be created (wrong licence key, Document Manager not installed, not Windows).</returns>
	public static SwDMApplication? GetApplication() => _swDocMgr;

	/// <summary>Lists the non-virtual external references of a document through the Document Manager (<c>GetAllExternalReferences4</c>).</summary>
	public List<string[]>? GetDependencies( string fileName, bool deep = false, bool noInterrupt = false )
	{
		SwDMDocument? rawDoc = null;
		try
		{
			if( !TryOpenDocument( fileName, noInterrupt, out _, out rawDoc ) )
				return null;
			if( rawDoc is not SwDMDocument19 swDoc )
				return !noInterrupt ? throw new Exception( "Failed to open solidworks file: " + fileName ) : null;

			SwDMSearchOption swSearchOpt = Started.GetSearchOptionObject();
			object? rawDepends = swDoc.GetAllExternalReferences4( swSearchOpt, out _, out object? oIsVirtual, out _ );
			return ExtractDependencies( rawDepends, oIsVirtual );
		}
		catch( Exception ex ) when( noInterrupt && ex is COMException or InvalidCastException )
		{
			HackLogger.Debug( nameof( SwDocMgr ), $"Could not read SolidWorks dependencies for '{fileName}': {ex.Message}", ex );
			return null;
		}
		finally
		{
			rawDoc?.CloseDoc();
		}
	}

	/// <summary>Reads file-level and per-configuration custom properties through the Document Manager.</summary>
	public List<Tuple<string, string, string, object>>? GetProperties( string fileName )
	{
		if( !TryOpenDocument( fileName, noInterrupt: false, out SwDmDocumentType swDocType, out SwDMDocument? swDoc ) )
			return null;

		List<Tuple<string, string, string, object>> lstProps = [];
		try
		{
			AddCustomProperties(
				lstProps,
				"",
				swDoc!.GetCustomPropertyNames(),
				name =>
				{
					object val = swDoc.GetCustomProperty( name, out SwDmCustomInfoType propType );
					return ( propType, val );
				} );

			if( swDocType == SwDmDocumentType.swDmDocumentDrawing )
				return lstProps;

			SwDMConfigurationMgr? swCfgMgr = swDoc.ConfigurationManager;
			if( swCfgMgr is not null )
			{
				foreach( string strConfigName in AsStrings( swCfgMgr.GetConfigurationNames() ) )
				{
					if( swCfgMgr.GetConfigurationByName( strConfigName ) is not SwDMConfiguration swCfg )
						continue;

					AddCustomProperties(
						lstProps,
						strConfigName,
						swCfg.GetCustomPropertyNames(),
						name =>
						{
							object val = swCfg.GetCustomProperty( name, out SwDmCustomInfoType propType );
							return ( propType, val );
						} );
				}
			}

			return lstProps;
		}
		finally
		{
			swDoc?.CloseDoc();
		}
	}

	/// <summary>Reads the saved preview straight from the file through <see cref="SwFileReader"/>; needs no Document Manager call.</summary>
	/// <param name="fileName">Path of the SolidWorks file.</param>
	/// <returns>The preview as PNG bytes, or null when there is none or the file can't be read.</returns>
	public byte[]? GetPreviewPng( string fileName ) => PreviewReader.GetPreviewPng( fileName );

	// Open helper

	private static SwDMApplication Started
		=> _swDocMgr ?? throw new InvalidOperationException( "The SolidWorks Document Manager was not started." );

	private static bool TryOpenDocument( string fileName, bool noInterrupt, out SwDmDocumentType docType, out SwDMDocument? doc )
	{
		doc = null;
		docType = SwDocumentTypes.Of( fileName );
		if( docType == SwDmDocumentType.swDmDocumentUnknown )
			return false;

		SwDMDocument? rawDoc = Started.GetDocument( fileName, docType, true, out SwDmDocumentOpenError nRetVal );
		if( SwDmDocumentOpenError.swDmDocumentOpenErrorNone != nRetVal || rawDoc is null )
		{
			rawDoc?.CloseDoc();
			if( !noInterrupt )
				throw new Exception( "Failed to open solidworks file: " + fileName );
			return false;
		}

		doc = rawDoc;
		return true;
	}

	// Pure mapping & COM array helpers

	internal static List<string[]> ExtractDependencies( object? rawDepends, object? oIsVirtual )
	{
		List<string[]> listDepends = [];
		if( rawDepends is not Array depArray || depArray.Length == 0 )
			return listDepends;

		listDepends.EnsureCapacity( depArray.Length );
		for( int i = 0; i < depArray.Length; i++ )
		{
			if( IsVirtualAt( oIsVirtual, i ) )
				continue;

			if( depArray.GetValue( i ) is string strFullName && strFullName.Length > 0 )
				listDepends.Add( [ SwReferenceResolver.FileName( strFullName ), strFullName ] );
		}
		return listDepends;
	}

	private static void AddCustomProperties(
		List<Tuple<string, string, string, object>> target,
		string configName,
		object? rawNames,
		Func<string, (SwDmCustomInfoType Type, object Value)> getProperty )
	{
		foreach( string propName in AsStrings( rawNames ) )
		{
			(SwDmCustomInfoType propType, object rawValue) = getProperty( propName );
			(string typeName, object value) = MapProperty( propType, rawValue );
			target.Add( Tuple.Create( configName, propName, typeName, value ) );
		}
	}

	private static (string Type, object Value) MapProperty( SwDmCustomInfoType type, object? value )
	{
		if( value is null )
			return ( "", "" );
		return type switch
		{
			SwDmCustomInfoType.swDmCustomInfoDate => value is DateTime dt
				? ( "date", dt )
				: DateTime.TryParse( Convert.ToString( value, CultureInfo.InvariantCulture ), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed )
					? ( "date", parsed )
					: ( "", value ),
			SwDmCustomInfoType.swDmCustomInfoNumber => decimal.TryParse( Convert.ToString( value, CultureInfo.InvariantCulture ), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal dec )
				? ( "number", dec )
				: ( "", value ),
			SwDmCustomInfoType.swDmCustomInfoText => ( "text", Convert.ToString( value, CultureInfo.InvariantCulture ) ?? "" ),
			SwDmCustomInfoType.swDmCustomInfoYesOrNo => ( "yesno", value is bool b ? b : string.Equals( Convert.ToString( value, CultureInfo.InvariantCulture ), "Yes", StringComparison.OrdinalIgnoreCase ) ),
			_ => ( "", value ),
		};
	}

	internal static bool IsVirtualAt( object? oIsVirtual, int index )
	{
		if( index < 0 || oIsVirtual is null )
			return false;
		if( oIsVirtual is bool[] bools )
			return index < bools.Length && bools[ index ];
		if( oIsVirtual is short[] shorts )
			return index < shorts.Length && shorts[ index ] != 0;
		if( oIsVirtual is Array arr && index < arr.Length )
		{
			return arr.GetValue( index ) switch
			{
				bool b => b,
				short s => s != 0,
				int i => i != 0,
				sbyte sb => sb != 0,
				byte by => by != 0,
				ushort us => us != 0,
				uint ui => ui != 0,
				long l => l != 0,
				IConvertible conv => SafeToBool( conv ),
				_ => false,
			};
		}
		return false;
	}

	internal static IEnumerable<string> AsStrings( object? value )
	{
		if( value is string[] arr )
		{
			for( int i = 0; i < arr.Length; i++ )
			{
				if( !string.IsNullOrEmpty( arr[ i ] ) )
					yield return arr[ i ];
			}
			yield break;
		}
		if( value is Array genericArr )
		{
			for( int i = 0; i < genericArr.Length; i++ )
			{
				if( genericArr.GetValue( i ) is string s && !string.IsNullOrEmpty( s ) )
					yield return s;
			}
		}
	}

	private static bool SafeToBool( IConvertible conv )
	{
		try
		{
			return conv.ToBoolean( CultureInfo.InvariantCulture );
		}
		catch
		{
			return false;
		}
	}
}
