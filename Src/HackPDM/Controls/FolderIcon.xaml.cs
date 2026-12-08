using HackPDM.Infrastructure;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace HackPDM.Controls;

public sealed partial class FolderIcon : UserControl
{
	private const double DefaultIconSize = 18.0;

	private readonly record struct FolderPalette(
		SolidColorBrush Closed, SolidColorBrush Highlight, SolidColorBrush OpenBack, SolidColorBrush OpenFront );

	private static readonly FolderPalette SyncedPalette = CreatePalette( 0xFF_C69749, 0xFF_E5C07B, 0xFF_9E7432, 0xFF_DFB468 );
	private static readonly FolderPalette RemotePalette = CreatePalette( 0xFF_3F8FB5, 0xFF_6CB8DC, 0xFF_2D6B8A, 0xFF_56A8CF );
	private static readonly FolderPalette LocalPalette = CreatePalette( 0xFF_B8944E, 0xFF_DCB76F, 0xFF_917036, 0xFF_D2AD64 );

	public static readonly DependencyProperty OriginProperty = DependencyProperty.Register(
		nameof( Origin ), typeof( FolderOriginKind ), typeof( FolderIcon ),
		new PropertyMetadata( FolderOriginKind.Synced, static ( d, e ) => ( (FolderIcon)d ).ApplyOrigin( (FolderOriginKind)e.NewValue ) ) );

	public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
		nameof( IsOpen ), typeof( bool ), typeof( FolderIcon ),
		new PropertyMetadata( false, static ( d, e ) => ( (FolderIcon)d ).ApplyIsOpen( (bool)e.NewValue ) ) );

	public static readonly DependencyProperty IsRootProperty = DependencyProperty.Register(
		nameof( IsRoot ), typeof( bool ), typeof( FolderIcon ),
		new PropertyMetadata( false, static ( d, e ) => ( (FolderIcon)d ).RootAccent.Visibility = ( (bool)e.NewValue ).ToVisibility() ) );

	public static readonly DependencyProperty IconSizeProperty = DependencyProperty.Register(
		nameof( IconSize ), typeof( double ), typeof( FolderIcon ),
		new PropertyMetadata( DefaultIconSize, static ( d, e ) =>
		{
			double size = e.NewValue is double v && v > 0 ? v : DefaultIconSize;
			( (FolderIcon)d ).IconBox.Width = ( (FolderIcon)d ).IconBox.Height = size;
		} ) );

	private FolderOriginKind? _appliedOrigin;

	public FolderOriginKind Origin
	{
		get => (FolderOriginKind)GetValue( OriginProperty );
		set => SetValue( OriginProperty, value );
	}

	public bool IsOpen
	{
		get => (bool)GetValue( IsOpenProperty );
		set => SetValue( IsOpenProperty, value );
	}

	public bool IsRoot
	{
		get => (bool)GetValue( IsRootProperty );
		set => SetValue( IsRootProperty, value );
	}

	public double IconSize
	{
		get => (double)GetValue( IconSizeProperty );
		set => SetValue( IconSizeProperty, value );
	}

	public FolderIcon()
	{
		InitializeComponent();
		ApplyIsOpen( false );
		RootAccent.Visibility = Visibility.Collapsed;
		ApplyOrigin( FolderOriginKind.Synced );
	}

	private static FolderPalette CreatePalette( uint closed, uint highlight, uint openBack, uint openFront )
		=> new( new( UiColors.ToUiColor( closed ) ), new( UiColors.ToUiColor( highlight ) ),
			new( UiColors.ToUiColor( openBack ) ), new( UiColors.ToUiColor( openFront ) ) );

	private void ApplyIsOpen( bool open )
	{
		ClosedGroup.Visibility = ( !open ).ToVisibility();
		OpenGroup.Visibility = open.ToVisibility();
	}

	private void ApplyOrigin( FolderOriginKind origin )
	{
		if( _appliedOrigin == origin )
			return;
		_appliedOrigin = origin;

		LocalBadge.Visibility = ( origin == FolderOriginKind.LocalOnly ).ToVisibility();
		RemoteBadge.Visibility = ( origin == FolderOriginKind.RemoteOnly ).ToVisibility();

		FolderPalette palette = origin switch
		{
			FolderOriginKind.RemoteOnly => RemotePalette,
			FolderOriginKind.LocalOnly => LocalPalette,
			_ => SyncedPalette,
		};
		ClosedFolderBody.Fill = palette.Closed;
		ClosedFolderHighlight.Fill = palette.Highlight;
		OpenFolderBack.Fill = palette.OpenBack;
		OpenFolderFront.Fill = palette.OpenFront;
	}
}
