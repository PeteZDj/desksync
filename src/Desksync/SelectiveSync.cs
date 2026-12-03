using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Desksync;

public sealed partial class Engine
{
    private async Task<string[]> IgnoreLines() => (await Get("db/ignores?folder="+Uri.EscapeDataString(Settings.FolderId)))["ignore"]
        ?.AsArray().Select(x=>x!.GetValue<string>()).ToArray()??[];
    public async Task<object> SelectionPage(string prefix)
    {
        var lines=await IgnoreLines();var selection=SyncSelection.Read(lines);
        return new {type="selection",all=selection.All,paths=selection.Paths,revision=SyncSelection.Revision(lines),
            tree=await SyncSelection.Browse(Get,Settings.FolderId,prefix)};
    }
    public async Task SaveSelection(bool all,string[] paths,string revision)
    {
        await mutation.WaitAsync();
        try{
            var lines=await IgnoreLines();
            if(SyncSelection.Revision(lines)!=revision)throw new IOException("Sync choices changed. Reopen the picker and try again.");
            var rules=SyncSelection.Create(all,paths).Apply(lines);
            using var response=await http.PostAsJsonAsync("db/ignores?folder="+Uri.EscapeDataString(Settings.FolderId),new {ignore=rules});
            response.EnsureSuccessStatusCode();
        }finally{mutation.Release();}
    }
}
