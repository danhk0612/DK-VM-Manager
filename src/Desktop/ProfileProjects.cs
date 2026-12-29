using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DK.Vm.Desktop;

public partial class ProfileDialog
{
    sealed class ProjectRow(Project project) : INotifyPropertyChanged
    {
        string name = project.Name;
        bool isDefault = project.Default;
        public string Name
        {
            get => name;
            set { name = value; Changed(nameof(Label)); }
        }
        public string Folder { get; set; } = project.Folder;
        public string Application { get; set; } = project.Application;
        public bool Default
        {
            get => isDefault;
            set { isDefault = value; Changed(nameof(Label)); Changed(nameof(Default)); }
        }
        public string Label => (Name.Trim().Length == 0 ? "새 프로젝트" : Name) + (Default ? " (기본)" : "");
        public event PropertyChangedEventHandler? PropertyChanged;
        void Changed(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    void SelectProject(object sender, SelectionChangedEventArgs e) => UpdateProjectEditor();

    void UpdateProjectEditor()
    {
        ProjectEditor.IsEnabled = Remove.IsEnabled = ProjectList.SelectedItem != null;
        EmptyProjects.Visibility = VisibleIf(projects.Count == 0);
    }

    void AddProject(object sender, RoutedEventArgs e)
    {
        var row = new ProjectRow(new("", mock ? @"D:\Demo\출력" : ""));
        projects.Add(row);
        ProjectList.SelectedItem = row;
        ProjectList.ScrollIntoView(row);
        ProjectName.Focus();
    }

    void RemoveProject(object sender, RoutedEventArgs e)
    {
        int index = ProjectList.SelectedIndex;
        if (index < 0) return;
        projects.RemoveAt(index);
        ProjectList.SelectedIndex = Math.Min(index, projects.Count - 1);
        UpdateProjectEditor();
    }

    void ChooseDefault(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: ProjectRow selected, IsChecked: true }) return;
        foreach (var row in projects)
            if (row != selected && row.Default) row.Default = false;
    }

    void BrowseOutput(object sender, RoutedEventArgs e)
    {
        if (mock || ProjectList.SelectedItem == null) return;
        var picker = new OpenFolderDialog { Title = "이 VM에 전송할 산출물 폴더 선택", DereferenceLinks = false };
        try
        {
            if (picker.ShowDialog(this) != true) return;
            string folder = Local(picker.FolderName);
            if (folder.Length <= 3) throw new VmException("INVALID_PROJECT");
            OutputFolder.SetCurrentValue(TextBox.TextProperty, folder);
            Feedback.Text = "";
        }
        catch { Feedback.Text = "드라이브 전체나 링크 대신 전용 로컬 산출물 폴더를 선택하세요."; }
    }

    void BrowseApp(object sender, RoutedEventArgs e)
    {
        if (mock || ProjectList.SelectedItem == null) return;
        try
        {
            string root = Local(OutputFolder.Text);
            if (root.Length <= 3 || !Directory.Exists(root))
            {
                Invalid(Projects, OutputFolder, "먼저 허용할 산출물 폴더를 선택하세요.");
                return;
            }
            var picker = new OpenFileDialog { Title = "산출물 폴더 아래의 실행 파일 선택",
                Filter = "실행 파일 (*.exe)|*.exe", InitialDirectory = root,
                CheckFileExists = true, DereferenceLinks = false };
            if (picker.ShowDialog(this) != true) return;
            string relative = Path.GetRelativePath(root, Local(picker.FileName));
            LocalPath.Below(root, relative);
            ProjectApp.SetCurrentValue(TextBox.TextProperty, relative);
            Feedback.Text = "";
        }
        catch { Feedback.Text = "허용 폴더 안에 있는 실행 파일을 선택하세요. 링크는 사용할 수 없습니다."; }
    }

    bool TryProjects(out Project[] allowed)
    {
        allowed = new Project[projects.Count];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < projects.Count; i++)
        {
            var row = projects[i];
            bool Reject(Control field, string message)
            {
                ProjectList.SelectedItem = row;
                ProjectList.ScrollIntoView(row);
                return Invalid(Projects, field, message);
            }
            string name = row.Name.Trim();
            if (name.Length is 0 or > 100 || name.Any(char.IsControl))
                return Reject(ProjectName, "프로젝트 이름을 1~100자로 입력하세요.");
            if (!names.Add(name)) return Reject(ProjectName, "프로젝트 이름이 중복됩니다. 다른 이름을 사용하세요.");
            string folder;
            try
            {
                folder = Local(row.Folder);
                if (folder.Length <= 3 || (!mock && !Directory.Exists(folder))) throw new VmException("INVALID_PROJECT");
            }
            catch { return Reject(OutputFolder, "링크를 거치지 않는 로컬 산출물 폴더를 선택하세요."); }

            string app = row.Application.Trim().Replace('/', '\\');
            if (app.Length > 0)
            {
                try
                {
                    if (!app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(app) ||
                        app.Split('\\').Any(part => part is "" or "." or "..")) throw new VmException("INVALID_PROJECT");
                    if (mock) LocalPath.Check(Path.Combine(folder, app));
                    else LocalPath.Below(folder, app);
                }
                catch { return Reject(ProjectApp, @"산출물 폴더 아래 .exe 파일의 상대 경로를 입력하세요. 예) bin\App.exe"); }
            }
            allowed[i] = new Project(name, folder, app, row.Default);
        }
        return true;
    }
}
