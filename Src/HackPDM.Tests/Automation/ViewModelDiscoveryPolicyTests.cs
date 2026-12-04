using System.ComponentModel;
using System.Reflection;

using HackPDM.Automation;

using Xunit;

namespace HackPDM.Tests.Automation;

public sealed class ViewModelDiscoveryPolicyTests
{
	private sealed class FakeNotifyVm : INotifyPropertyChanged
	{
		public event PropertyChangedEventHandler? PropertyChanged
		{
			add { }
			remove { }
		}
	}

	private sealed class FakePageWithVm
	{
		public FakeNotifyVm ViewModel { get; } = new();
	}

	private sealed class FakeElementWithNonNotifyVm
	{
		public string ViewModel => "not-a-vm";
	}

	private sealed class FakePlainElement;

	private class ItemsControl;
	private class ListView : ItemsControl;
	private sealed class TreeView : ItemsControl;
	private sealed class TableView : ListView;
	private class TabView;
	private class NodeGraphView;
	private class TextBlock;

	private class ContentControl;
	private class Frame : ContentControl;
	private class Page : ContentControl;
	private class Panel;
	private sealed class Grid : Panel;
	private sealed class Border;

	[Fact]
	public void GetViewModelProperty_FindsAndCachesNotifyPropertyChangedViewModelsOnly()
	{
		PropertyInfo? first = ViewModelDiscoveryPolicy.GetViewModelProperty( typeof( FakePageWithVm ) );
		PropertyInfo? second = ViewModelDiscoveryPolicy.GetViewModelProperty( typeof( FakePageWithVm ) );
		Assert.NotNull( first );
		Assert.Same( first, second );

		Assert.Null( ViewModelDiscoveryPolicy.GetViewModelProperty( typeof( FakeElementWithNonNotifyVm ) ) );
		Assert.Null( ViewModelDiscoveryPolicy.GetViewModelProperty( typeof( FakePlainElement ) ) );
	}

	[Theory]
	[InlineData( typeof( ItemsControl ), true )]
	[InlineData( typeof( ListView ), true )]
	[InlineData( typeof( TreeView ), true )]
	[InlineData( typeof( TableView ), true )]
	[InlineData( typeof( TabView ), true )]
	[InlineData( typeof( NodeGraphView ), true )]
	[InlineData( typeof( TextBlock ), true )]
	[InlineData( typeof( Frame ), false )]
	[InlineData( typeof( Page ), false )]
	[InlineData( typeof( Grid ), false )]
	[InlineData( typeof( Border ), false )]
	public void ShouldSkipSubtreeByTypeHierarchy_PrunesHeavyControls_AndKeepsNavigationContainers( Type type, bool expectedSkip )
	{
		Assert.Equal( expectedSkip, ViewModelDiscoveryPolicy.ShouldSkipSubtreeByTypeHierarchy( type ) );
	}
}
