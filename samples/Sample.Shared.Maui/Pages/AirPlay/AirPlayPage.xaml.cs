namespace Sample.Shared.Maui.Pages.AirPlay;

public partial class AirPlayPage : ContentPage
{
    public AirPlayPage() => InitializeComponent();

    protected override void OnAppearing()
    {
        base.OnAppearing();
        if (this.BindingContext is AirPlayViewModel vm)
            vm.LoadCommand.Execute(null);
    }
}
