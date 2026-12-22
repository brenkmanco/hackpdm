using System.Diagnostics.CodeAnalysis;

#if HAS_SWDOCMGR
using HackPDM.Core.Odoo;
#endif

namespace HackPDM.Core.SolidWorks;

/// <summary>Holds the process-wide SolidWorks file reader.</summary>
public class SolidWorksUtil
{
	private static readonly Lock s_gate = new();
	private static ISwDocumentReader? s_docMgr;
	private static bool s_isExplicit;
	private static string? s_initializedSwApi;

	/// <summary>
	/// Reads SolidWorks references and properties. On Windows with a Document Manager licence key
	/// this is the SolidWorks Document Manager; everywhere else (or when it can't start) the
	/// managed <see cref="SwFileReader"/>, which needs no SolidWorks components.
	/// </summary>
	/// <value>
	/// Created lazily from <see cref="OdooDefaults.Instance"/>'s SwApi key and refreshed automatically
	/// if SwApi becomes available after an earlier pre-login read. Can be replaced explicitly (for example in tests).
	/// </value>
	[AllowNull]
	public static ISwDocumentReader DocMgr
	{
		get
		{
			lock( s_gate ) {
				if( s_isExplicit && s_docMgr is not null ) {
					return s_docMgr;
				}

#if HAS_SWDOCMGR
				string currentKey = OperatingSystem.IsWindows()
					? ( OdooDefaults.Instance?.Lookups.SwApi ?? string.Empty )
					: string.Empty;
				if( s_docMgr is null || !string.Equals( s_initializedSwApi, currentKey, StringComparison.Ordinal ) ) {
					s_docMgr = CreateReader( currentKey );
					s_initializedSwApi = currentKey;
					s_isExplicit = false;
				}
#else
				if( s_docMgr is null ) {
					s_docMgr = new SwFileReader();
					s_initializedSwApi = string.Empty;
					s_isExplicit = false;
				}
#endif
				return s_docMgr;
			}
		}
		set
		{
			lock( s_gate ) {
				s_docMgr = value;
				s_isExplicit = value is not null;
				if( value is null ) {
					s_initializedSwApi = null;
				}
			}
		}
	}

	/// <summary>Clears the cached reader so the next access to <see cref="DocMgr"/> re-evaluates the current <see cref="OdooDefaults.Instance"/> configuration.</summary>
	public static void Reset()
	{
		lock( s_gate ) {
			s_docMgr = null;
			s_isExplicit = false;
			s_initializedSwApi = null;
#if HAS_SWDOCMGR
			SwDocMgr.ClearCachedApplication();
#endif
		}
	}

#if HAS_SWDOCMGR
	private static ISwDocumentReader CreateReader( string swApi )
	{
		if( OperatingSystem.IsWindows() && !string.IsNullOrEmpty( swApi ) ) {
			SwDocMgr docMgr = new( swApi );
			if( docMgr.IsInitialized ) {
				return docMgr;
			}
		} else {
			SwDocMgr.ClearCachedApplication();
		}
		return new SwFileReader();
	}
#endif
}