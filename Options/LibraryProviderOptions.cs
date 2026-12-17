using System.Collections.Generic;
using System.ComponentModel;
using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using MediaBrowser.Model.Attributes;

namespace MediaInfoKeeper.Options {
    public sealed class LibraryProviderOptions : EditableOptionsBase {
        public override string EditorTitle => "批量配置媒体库";
        public override string EditorDescription => string.Empty;

        [Browsable(false)] public List<EditorSelectOption> Libraries { get; set; } = new();

        [DisplayName("目标媒体库")]
        [Description("可多选。只修改勾选的媒体库。")]
        [EditMultilSelect, SelectItemsSource(nameof(Libraries))]
        public string Targets { get; set; } = string.Empty;

        [DisplayName("启用项与优先级")]
        [Description("批量应用会用右栏的名单和顺序覆盖所选媒体库的当前设置。")]
        public string MikProviderTransfer { get; set; } = string.Empty;
    }
}
