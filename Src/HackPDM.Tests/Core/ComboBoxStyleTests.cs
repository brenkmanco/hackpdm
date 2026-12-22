using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace HackPDM.Tests.Core;

public sealed class ComboBoxStyleTests
{
	private static readonly XNamespace PresentationNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
	private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml";

	private static readonly string[] ConsumerViews =
	[
		Path.Combine( "Src", "HackPDM", "Settings", "AccessibilitySettingsView.xaml" ),
		Path.Combine( "Src", "HackPDM", "Themes", "ThemeEditorView.xaml" ),
		Path.Combine( "Src", "HackPDM", "Search", "SearchOdooView.xaml" ),
		Path.Combine( "Src", "HackPDM", "Login", "ProfileManagerView.xaml" ),
	];

	[Fact]
	public void HackOutlinedComboBoxStyle_UsesCarouselPanel_NotItemsStackPanel()
	{
		XElement style = LoadHackOutlinedComboBoxStyle();
		XElement? itemsPanelSetter = FindSetter( style, "ItemsPanel" );

		Assert.NotNull( itemsPanelSetter );
		XElement? itemsPanelTemplate = itemsPanelSetter.Descendants( PresentationNs + "ItemsPanelTemplate" ).FirstOrDefault();
		Assert.NotNull( itemsPanelTemplate );

		XElement[] panelElements = itemsPanelTemplate.Elements().ToArray();
		Assert.Single( panelElements );
		Assert.Equal( "CarouselPanel", panelElements[ 0 ].Name.LocalName );
		Assert.DoesNotContain(
			itemsPanelTemplate.Descendants(),
			static e => string.Equals( e.Name.LocalName, "ItemsStackPanel", StringComparison.Ordinal ) );
	}

	[Fact]
	public void HackOutlinedComboBoxStyle_PreservesWinUiTemplatePartsAndPopupHierarchy()
	{
		XElement style = LoadHackOutlinedComboBoxStyle();
		XElement template = GetControlTemplate( style );
		Dictionary<string, XElement> namedParts = GetNamedParts( template );

		AssertPartType( namedParts, "LayoutRoot", "Grid" );
		AssertPartType( namedParts, "Background", "Border" );
		AssertPartType( namedParts, "HeaderContentPresenter", "ContentPresenter" );
		AssertPartType( namedParts, "ContentPresenter", "ContentPresenter" );
		AssertPartType( namedParts, "PlaceholderTextBlock", "TextBlock" );
		Assert.True( namedParts.ContainsKey( "DropDownGlyph" ), "Missing DropDownGlyph template part." );
		AssertPartType( namedParts, "Popup", "Popup" );
		AssertPartType( namedParts, "PopupBorder", "Border" );
		AssertPartType( namedParts, "ScrollViewer", "ScrollViewer" );

		XElement popup = namedParts[ "Popup" ];
		XElement popupBorder = namedParts[ "PopupBorder" ];
		XElement scrollViewer = namedParts[ "ScrollViewer" ];

		Assert.Contains( popupBorder, popup.Descendants() );
		Assert.Contains( scrollViewer, popupBorder.Descendants() );
		Assert.NotEmpty( scrollViewer.Descendants( PresentationNs + "ItemsPresenter" ) );
	}

	[Fact]
	public void HackOutlinedComboBoxStyle_HasRequiredVisualStatesAndValidTargets()
	{
		XElement style = LoadHackOutlinedComboBoxStyle();
		XElement template = GetControlTemplate( style );
		Dictionary<string, XElement> namedParts = GetNamedParts( template );

		Dictionary<string, HashSet<string>> groups = template
			.Descendants( PresentationNs + "VisualStateGroup" )
			.ToDictionary(
				static g => (string?)g.Attribute( XamlNs + "Name" ) ?? string.Empty,
				static g => g.Elements( PresentationNs + "VisualState" )
					.Select( static s => (string?)s.Attribute( XamlNs + "Name" ) ?? string.Empty )
					.ToHashSet( StringComparer.Ordinal ),
				StringComparer.Ordinal );

		AssertContainsStates( groups, "CommonStates", [ "Normal", "PointerOver", "Pressed", "Disabled" ] );
		AssertContainsStates( groups, "FocusStates", [ "Focused", "FocusedPressed", "Unfocused", "PointerFocused", "FocusedDropDown" ] );
		AssertContainsStates( groups, "DropDownStates", [ "Opened", "Closed" ] );

		foreach( XElement setter in template.Descendants( PresentationNs + "VisualStateGroup" ).Descendants( PresentationNs + "Setter" ) ) {
			string? target = (string?)setter.Attribute( "Target" );
			Assert.False( string.IsNullOrWhiteSpace( target ), "VisualState Setter is missing Target." );
			int dotIndex = target.IndexOf( '.', StringComparison.Ordinal );
			Assert.True( dotIndex > 0, $"VisualState Setter Target '{target}' must include element name and property." );
			string partName = target[ ..dotIndex ];
			Assert.True( namedParts.ContainsKey( partName ), $"VisualState Setter targets missing template part '{partName}'." );
		}
	}

	[Fact]
	public void HackOutlinedComboBoxStyle_BoundsDropDownHeightAndBindsContentMinWidth()
	{
		XElement style = LoadHackOutlinedComboBoxStyle();
		XElement? maxHeightSetter = FindSetter( style, "MaxDropDownHeight" );
		Assert.NotNull( maxHeightSetter );
		string? maxHeightRaw = (string?)maxHeightSetter.Attribute( "Value" );
		Assert.True( double.TryParse( maxHeightRaw, out double maxHeight ) && double.IsFinite( maxHeight ) && maxHeight > 0 );

		XElement template = GetControlTemplate( style );
		bool bindsMinWidth = template.Descendants()
			.Select( static e => (string?)e.Attribute( "MinWidth" ) )
			.Any( static v => v is not null && v.Contains( "TemplateSettings.DropDownContentMinWidth", StringComparison.Ordinal ) );
		Assert.True( bindsMinWidth, "Template must bind DropDownContentMinWidth to TemplateSettings." );
	}

	[Fact]
	public void ConsumerViews_ComboBoxes_AvoidWinUiConflicts()
	{
		string repoRoot = FindRepoRoot();
		foreach( string relativePath in ConsumerViews ) {
			string fullPath = Path.Combine( repoRoot, relativePath );
			XDocument doc = XDocument.Load( fullPath );
			foreach( XElement combo in doc.Descendants( PresentationNs + "ComboBox" ) ) {
				bool hasDisplayMemberPath = combo.Attribute( "DisplayMemberPath" ) is not null;
				bool hasItemTemplate = combo.Attribute( "ItemTemplate" ) is not null
					|| combo.Element( PresentationNs + "ComboBox.ItemTemplate" ) is not null;
				Assert.False(
					hasDisplayMemberPath && hasItemTemplate,
					$"ComboBox in '{relativePath}' sets both DisplayMemberPath and ItemTemplate." );

				Assert.DoesNotContain(
					combo.Descendants( PresentationNs + "ItemsStackPanel" ),
					static _ => true );
			}
		}
	}

	private static void AssertPartType( Dictionary<string, XElement> namedParts, string name, string expectedLocalName )
	{
		Assert.True( namedParts.TryGetValue( name, out XElement? element ), $"Missing template part '{name}'." );
		Assert.Equal( expectedLocalName, element.Name.LocalName );
	}

	private static void AssertContainsStates(
		Dictionary<string, HashSet<string>> groups,
		string groupName,
		string[] expectedStates )
	{
		Assert.True( groups.TryGetValue( groupName, out HashSet<string>? actual ), $"Missing VisualStateGroup '{groupName}'." );
		foreach( string state in expectedStates ) {
			Assert.True( actual.Contains( state ), $"VisualStateGroup '{groupName}' is missing state '{state}'." );
		}
	}

	private static XElement LoadHackOutlinedComboBoxStyle()
	{
		string path = Path.Combine( FindRepoRoot(), "Src", "HackPDM", "Styles", "HackControls.xaml" );
		XDocument doc = XDocument.Load( path );
		XElement? style = doc.Descendants( PresentationNs + "Style" )
			.FirstOrDefault( static s => string.Equals( (string?)s.Attribute( XamlNs + "Key" ), "HackOutlinedComboBoxStyle", StringComparison.Ordinal ) );
		Assert.NotNull( style );
		Assert.Equal( "ComboBox", ( string? )style.Attribute( "TargetType" ) );
		return style;
	}

	private static XElement? FindSetter( XElement style, string propertyName )
	{
		return style.Elements( PresentationNs + "Setter" )
			.FirstOrDefault( s => string.Equals( ( string? )s.Attribute( "Property" ), propertyName, StringComparison.Ordinal ) );
	}

	private static XElement GetControlTemplate( XElement style )
	{
		XElement? templateSetter = FindSetter( style, "Template" );
		Assert.NotNull( templateSetter );
		XElement? template = templateSetter.Descendants( PresentationNs + "ControlTemplate" ).FirstOrDefault();
		Assert.NotNull( template );
		Assert.Equal( "ComboBox", ( string? )template.Attribute( "TargetType" ) );
		return template;
	}

	private static Dictionary<string, XElement> GetNamedParts( XElement template )
	{
		Dictionary<string, XElement> parts = new( StringComparer.Ordinal );
		foreach( XElement element in template.Descendants() ) {
			string? name = (string?)element.Attribute( XamlNs + "Name" );
			if( !string.IsNullOrEmpty( name ) && element.Name != PresentationNs + "VisualStateGroup" && element.Name != PresentationNs + "VisualState" ) {
				parts.TryAdd( name, element );
			}
		}
		return parts;
	}

	private static string FindRepoRoot()
	{
		DirectoryInfo? dir = new( AppContext.BaseDirectory );
		while( dir is not null ) {
			if( File.Exists( Path.Combine( dir.FullName, "HackPDM.sln" ) ) ) {
				return dir.FullName;
			}
			dir = dir.Parent;
		}
		throw new DirectoryNotFoundException( "Could not locate repository root containing HackPDM.sln." );
	}
}