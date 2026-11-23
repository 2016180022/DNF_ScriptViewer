using DNF_ScriptViewer.Core.Loading;
using Microsoft.JSInterop;

namespace DNF_ScriptViewer.Web;

/// <summary>브라우저 "폴더 열기"로 고른 Data 폴더에서 바로 읽음 (읽기 전용, 고른 폴더 밖은 못 읽음).
/// 데이터를 고친 뒤 "다시 불러오기"만 누르면 다시 빌드하지 않고 반영됨. 없는 파일은 null</summary>
public sealed class FolderDataSource(IJSObjectReference js) : IDataSource
{
    public async Task<string?> ReadTextAsync(string relativePath) =>
        await js.InvokeAsync<string?>("readDataFile", relativePath);
}
