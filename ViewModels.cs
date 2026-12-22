using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using ClaudeTransfer.Core;

namespace ClaudeTransfer
{
    public class Notify : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Raise([CallerMemberName] string n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public class ItemVM : Notify
    {
        public Item Item { get; }
        public event Action Changed;
        bool on;
        public ItemVM(Item i, bool check) { Item = i; on = check; }
        public bool IsChecked { get => on; set { if (on == value) return; on = value; Raise(); Changed?.Invoke(); } }
        public void Set(bool v) { on = v; Raise(nameof(IsChecked)); }
        bool can, files;
        /// <summary>Рядом с сессией можно включить обмен файлами её папки через облако.</summary>
        public bool CanFiles { get => can; set { if (can == value) return; can = value; Raise(); } }
        public bool FilesOn { get => files; set { if (files == value) return; files = value; Raise(); Raise(nameof(FilesTip)); } }
        public string FilesTip => files ? "Файлы папки синхронизируются. Настроить" : "Синхронизировать и файлы папки";
        bool canCloud, off;
        /// <summary>Сессию можно исключить из обмена с Диском.</summary>
        public bool CanCloud { get => canCloud; set { if (canCloud == value) return; canCloud = value; Raise(); } }
        public bool CloudOff { get => off; set { if (off == value) return; off = value; Raise(); Raise(nameof(CloudTip)); } }
        public string CloudTip => off ? "Не синхронизируется с Диском. Включить" : "Синхронизируется с Диском. Выключить";
        public string Title => Item.Title;
        public string Detail => Item.Detail;
        public bool HasDetail => !string.IsNullOrEmpty(Item.Detail);
        public string Size => Item.Bytes == 0 && Item.Optional ? "" : Fs.Size(Item.Bytes);
        public string Date => Item.Time <= 0 ? "" : DateTimeOffset.FromUnixTimeMilliseconds(Item.Time).LocalDateTime.ToString("dd.MM.yyyy HH:mm");
    }

    public class CategoryVM : Notify
    {
        public string Kind { get; }
        public ObservableCollection<ItemVM> Items { get; } = new ObservableCollection<ItemVM>();
        public ICollectionView View { get; }
        public event Action Changed;
        public CategoryVM(string kind) { Kind = kind; View = CollectionViewSource.GetDefaultView(Items); }
        public string Title => Kinds.Title(Kind);
        public string Count => Items.Count(i => i.IsChecked) + " из " + Items.Count;
        public bool? IsChecked
        {
            get { int n = Items.Count(i => i.IsChecked); return n == 0 ? false : n == Items.Count ? true : (bool?)null; }
            set { SetAll(value ?? false); }
        }
        public void SetAll(bool v, bool visibleOnly = false)
        {
            foreach (var i in visibleOnly ? View.Cast<ItemVM>().ToList() : Items.ToList()) i.Set(v);
            Refresh();
        }
        public void Add(ItemVM i, int at = -1) { i.Changed += Refresh; Items.Insert(at < 0 ? Items.Count : at, i); Refresh(); }
        void Refresh() { Raise(nameof(IsChecked)); Raise(nameof(Count)); Changed?.Invoke(); }
    }

    public class PickerVM : Notify
    {
        public ObservableCollection<CategoryVM> Categories { get; } = new ObservableCollection<CategoryVM>();
        CategoryVM current; string search = "";
        public event Action Changed;

        public CategoryVM Current { get => current; set { current = value; Raise(); Filter(); } }
        public string Search { get => search; set { search = value ?? ""; Raise(); Filter(); } }
        void Filter()
        {
            if (current == null) return;
            var q = search.Trim();
            current.View.Filter = q == "" ? (Predicate<object>)null : o => Has(((ItemVM)o).Title, q) || Has(((ItemVM)o).Detail, q);
        }
        static bool Has(string s, string q) => s != null && s.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0;

        public void Load(IEnumerable<Item> items, bool alwaysFolders, Func<Item, bool> check)
        {
            Categories.Clear();
            var all = items.ToList();
            foreach (var k in Kinds.Order)
            {
                var own = all.Where(i => i.Kind == k).ToList();
                if (own.Count == 0 && !(alwaysFolders && k == Kinds.Folder)) continue;
                var c = new CategoryVM(k);
                foreach (var i in own) c.Add(new ItemVM(i, check(i)));
                c.Changed += () => { Raise(nameof(Summary)); Changed?.Invoke(); };
                Categories.Add(c);
            }
            Current = Categories.FirstOrDefault();
            Raise(nameof(Summary)); Changed?.Invoke();
        }

        public List<Item> Selected => Categories.SelectMany(c => c.Items).Where(i => i.IsChecked).Select(i => i.Item).ToList();
        public string Summary { get { var s = Selected; return s.Count == 0 ? "Ничего не выбрано" : "Выбрано: " + s.Count + " · " + Fs.Size(s.Sum(i => i.Bytes)); } }
    }

    public class FolderVM : Notify
    {
        public string From { get; set; }
        string to;
        public string To { get => to; set { to = value; Raise(); } }
    }
}
