using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using HackPDM.Windowing;

using Windows.Storage;
using Windows.Storage.Pickers;

namespace HackPDM.Dialogs;

public interface IFilePickerService
{
	Task<string?> PickOpenFileAsync( string extension );
	Task<string?> PickOpenFileAsync( IReadOnlyList<string> extensions );
	Task<string?> PickSaveFileAsync( string typeLabel, string extension, string suggestedName );
	Task<string?> PickFolderAsync();
}

public sealed class FilePickerService : IFilePickerService
{
	public Task<string?> PickOpenFileAsync( string extension ) => PickOpenFileAsync( [ extension ] );

	public async Task<string?> PickOpenFileAsync( IReadOnlyList<string> extensions )
	{
		FileOpenPicker picker = Attach( new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary } );
		foreach( string ext in extensions )
			picker.FileTypeFilter.Add( ext );
		return PathOrNull( await picker.PickSingleFileAsync().AsTask() );
	}

	public async Task<string?> PickSaveFileAsync( string typeLabel, string extension, string suggestedName )
	{
		FileSavePicker picker = Attach( new FileSavePicker
		{
			SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
			SuggestedFileName = suggestedName,
			DefaultFileExtension = extension,
		} );
		picker.FileTypeChoices.Add( typeLabel, [ extension ] );
		return PathOrNull( await picker.PickSaveFileAsync().AsTask() );
	}

	public async Task<string?> PickFolderAsync()
	{
		FolderPicker picker = Attach( new FolderPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary } );
		picker.FileTypeFilter.Add( "*" );
		return PathOrNull( await picker.PickSingleFolderAsync().AsTask() );
	}

	private static string? PathOrNull( IStorageItem? item )
		=> string.IsNullOrEmpty( item?.Path ) ? null : item.Path;

	private static TPicker Attach<TPicker>( TPicker picker ) where TPicker : notnull
	{
#if WINDOWS
		if( HackApp.Window is { } window )
			WinRT.Interop.InitializeWithWindow.Initialize( picker, window.IntPtrHandle );
#endif
		return picker;
	}
}
