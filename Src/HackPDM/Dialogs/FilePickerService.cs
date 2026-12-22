using System;
using System.Collections.Generic;
using System.Threading.Tasks;

using HackPDM.Infrastructure;
using HackPDM.Windowing;

#if WINDOWS
using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;
#else
using Windows.Storage;
using Windows.Storage.Pickers;
#endif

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
	public Task<string?> PickOpenFileAsync( string extension ) => this.PickOpenFileAsync( [ extension ] );

	public Task<string?> PickOpenFileAsync( IReadOnlyList<string> extensions )
	{
		ArgumentNullException.ThrowIfNull( extensions );
		return RunOnUiAsync( () => PickOpenFileOnUiAsync( extensions ) );
	}

	public Task<string?> PickSaveFileAsync( string typeLabel, string extension, string suggestedName )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( typeLabel );
		ArgumentException.ThrowIfNullOrWhiteSpace( extension );
		return RunOnUiAsync( () => PickSaveFileOnUiAsync( typeLabel, extension, suggestedName ) );
	}

	public Task<string?> PickFolderAsync()
		=> RunOnUiAsync( PickFolderOnUiAsync );

	private static async Task<string?> PickOpenFileOnUiAsync( IReadOnlyList<string> extensions )
	{
#if WINDOWS
		WindowId windowId = WindowHelper.GetActiveWindowId();
		FileOpenPicker picker = new( windowId ) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
		foreach( string ext in extensions ) {
			if( NormalizeExtension( ext ) is { } normalized )
				picker.FileTypeFilter.Add( normalized );
		}
		if( picker.FileTypeFilter.Count == 0 )
			picker.FileTypeFilter.Add( "*" );
		PickFileResult? picked = await picker.PickSingleFileAsync();
		return PathOrNull( picked?.Path );
#else
		FileOpenPicker picker = new() { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
		foreach( string ext in extensions ) {
			if( NormalizeExtension( ext ) is { } normalized )
				picker.FileTypeFilter.Add( normalized );
		}
		if( picker.FileTypeFilter.Count == 0 )
			picker.FileTypeFilter.Add( "*" );
		StorageFile? picked = await picker.PickSingleFileAsync().AsTask();
		return PathOrNull( picked?.Path );
#endif
	}

	private static async Task<string?> PickSaveFileOnUiAsync( string typeLabel, string extension, string suggestedName )
	{
		string normalized = NormalizeExtension( extension ) ?? extension;
#if WINDOWS
		WindowId windowId = WindowHelper.GetActiveWindowId();
		FileSavePicker picker = new( windowId )
		{
			SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
			SuggestedFileName = suggestedName,
			DefaultFileExtension = normalized,
		};
		picker.FileTypeChoices.Add( typeLabel, new List<string> { normalized } );
		PickFileResult? picked = await picker.PickSaveFileAsync();
		return PathOrNull( picked?.Path );
#else
		FileSavePicker picker = new()
		{
			SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
			SuggestedFileName = suggestedName,
			DefaultFileExtension = normalized,
		};
		picker.FileTypeChoices.Add( typeLabel, new List<string> { normalized } );
		StorageFile? picked = await picker.PickSaveFileAsync().AsTask();
		return PathOrNull( picked?.Path );
#endif
	}

	private static async Task<string?> PickFolderOnUiAsync()
	{
#if WINDOWS
		WindowId windowId = WindowHelper.GetActiveWindowId();
		FolderPicker picker = new( windowId ) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
		PickFolderResult? picked = await picker.PickSingleFolderAsync();
		return PathOrNull( picked?.Path );
#else
		FolderPicker picker = new() { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
		picker.FileTypeFilter.Add( "*" );
		StorageFolder? picked = await picker.PickSingleFolderAsync().AsTask();
		return PathOrNull( picked?.Path );
#endif
	}

	private static string? NormalizeExtension( string? extension )
	{
		if( string.IsNullOrWhiteSpace( extension ) )
			return null;
		string trimmed = extension.Trim();
		if( trimmed == "*" )
			return "*";
		return trimmed.StartsWith( '.' ) ? trimmed : $".{trimmed}";
	}

	private static string? PathOrNull( string? path )
		=> string.IsNullOrEmpty( path ) ? null : path;

	private static async Task<string?> RunOnUiAsync( Func<Task<string?>> work )
	{
		if( UiDispatcher.Current.HasThreadAccess )
			return await work();
		Task<string?>? inner = null;
		await UiDispatcher.Current.RunAsync( () => inner = work() ).ConfigureAwait( false );
		return inner is not null ? await inner.ConfigureAwait( false ) : null;
	}
}