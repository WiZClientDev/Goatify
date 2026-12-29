using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Goatify.Infrastructure;
using Goatify.Models;
using Goatify.Services;
using Goatify.Services.Spotify;

namespace Goatify.ViewModels;

/// <summary>State and commands behind the main window: navigation, library, search, hero and player bar.</summary>
public sealed class MainViewModel : ObservableObject
{
    private const string PageHome = "Home";
    private const string PageSearch = "Search";
    private const string PageLibrary = "Library";
    private const string PageSettings = "Settings";

    private const string TabPlaylists = "Playlists";
    private const string TabLiked = "Liked";
    private const string TabRecent = "Recent";

    private readonly AppServices _services;
    private readonly DispatcherTimer _toastTimer;
    private CancellationTokenSource? _searchCts;

    private bool _initialized;
    private int _loadVersion;

    private string _currentPage = PageHome;
    private bool _isConnected;
    private UserProfile? _userProfile;

    private bool _isHomeLoading;
    private bool _isLibraryLoading;
    private string _homeError = "";

    private List<Track> _recentlyPlayed = new();
    private List<Track> _topTracks = new();
    private ObservableCollection<PlaylistSummary> _playlists = new();
    private ObservableCollection<Track> _savedTracks = new();
    private List<DeviceInfo> _devices = new();
    private ObservableCollection<Track> _playlistTracks = new();
    private List<PlaylistSummary> _homePlaylists = new();
    private bool _isSavedTracksLoading;
    private int _savedTracksTotal;
    private int _playlistLoadVersion;
    private Task _savedTracksLoadingTask = Task.CompletedTask;

    private string _searchQuery = "";
    private SearchResults _searchResults = new();
    private bool _isSearching;
    private string _searchMessage = "";

    private string _libraryTab = TabPlaylists;
    private PlaylistSummary? _selectedPlaylist;
    private bool _isPlaylistLoading;

    private string _toastMessage = "";
    private bool _hasToast;
    private bool _soloistNoticeDismissed;
    private bool _lastAudioKeysRefused;

    public MainViewModel(AppServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            if (_hasToast)
            {
                _hasToast = false;
                OnPropertyChanged(nameof(HasToast));
            }
        };

        NavigateCommand = new RelayCommand<string>(p => NavigateTo(p ?? PageHome));
        DismissSoloistNoticeCommand = new RelayCommand(DismissSoloistNotice);
        ConnectSpotifyCommand = new RelayCommand(() => NavigateTo(PageSettings));
        RefreshCommand = new AsyncRelayCommand(RefreshCurrentAsync);

        PlayPauseCommand = new AsyncRelayCommand(() => _services.Playback.PlayPauseAsync());
        NextCommand = new AsyncRelayCommand(() => _services.Playback.NextAsync());
        PreviousCommand = new AsyncRelayCommand(() => _services.Playback.PreviousAsync());
        ToggleShuffleCommand = new AsyncRelayCommand(() => _services.Playback.SetShuffleAsync(!Player.Shuffle));
        CycleRepeatCommand = new AsyncRelayCommand(CycleRepeatAsync);
        LikeCommand = new AsyncRelayCommand(() => _services.Playback.ToggleSavedAsync());

        HeroPrimaryCommand = new AsyncRelayCommand(HeroPrimaryAsync);

        PlayRecentTrackCommand = new AsyncRelayCommand<Track>(t => PlayFromListAsync(RecentlyPlayed, t));
        PlayTopTrackCommand = new AsyncRelayCommand<Track>(t => PlayFromListAsync(TopTracks, t));
        PlaySearchTrackCommand = new AsyncRelayCommand<Track>(t => PlayFromListAsync(SearchResults.Tracks, t));
        PlaySavedTrackCommand = new AsyncRelayCommand<Track>(t => PlayFromListAsync(SavedTracks, t));
        PlayPlaylistTrackCommand = new AsyncRelayCommand<Track>(t => PlayFromListAsync(PlaylistTracks, t));
        PlayLikedCommand = new AsyncRelayCommand(PlayLikedAsync);
        ShuffleLikedCommand = new AsyncRelayCommand(ShuffleLikedAsync);

        PlayPlaylistCommand = new AsyncRelayCommand<PlaylistSummary>(PlayPlaylistAsync);
        OpenPlaylistCommand = new AsyncRelayCommand<PlaylistSummary>(OpenPlaylistAsync);
        ClosePlaylistCommand = new RelayCommand(ClosePlaylist);
        PlayAlbumCommand = new AsyncRelayCommand<AlbumSummary>(PlayAlbumAsync);
        PlayArtistCommand = new AsyncRelayCommand<ArtistSummary>(PlayArtistAsync);

        RetrySearchCommand = new RelayCommand(RestartSearch);
        ClearSearchCommand = new RelayCommand(() => SearchQuery = "");
        SearchSuggestionCommand = new RelayCommand<string>(q =>
        {
            if (!string.IsNullOrWhiteSpace(q)) SearchQuery = q;
        });

        TransferDeviceCommand = new AsyncRelayCommand<DeviceInfo>(TransferDeviceAsync);
        OpenSpotifyCommand = new RelayCommand(OpenSpotify);
    }

    // ---------------------------------------------------------------------
    // Core services and navigation
    // ---------------------------------------------------------------------

    public PlayerState Player => _services.Player;
    public bool IsDemoMode => _services.IsDemoMode;
    public bool ShowEffects => !_services.Settings.Settings.ReduceEffects;

    public string CurrentPage => _currentPage;

    public string CurrentPageTitle => _currentPage switch
    {
        PageSearch => "Search",
        PageLibrary => "Library",
        PageSettings => "Settings",
        _ => "Home"
    };

    public bool IsHomePage
    {
        get => _currentPage == PageHome;
        set { if (value) NavigateTo(PageHome); }
    }

    public bool IsSearchPage
    {
        get => _currentPage == PageSearch;
        set { if (value) NavigateTo(PageSearch); }
    }

    public bool IsLibraryPage
    {
        get => _currentPage == PageLibrary;
        set { if (value) NavigateTo(PageLibrary); }
    }

    public bool IsSettingsPage
    {
        get => _currentPage == PageSettings;
        set { if (value) NavigateTo(PageSettings); }
    }

    public void NavigateTo(string page)
    {
        var canonical = page?.Trim().ToLowerInvariant() switch
        {
            "search" => PageSearch,
            "library" => PageLibrary,
            "settings" => PageSettings,
            _ => PageHome
        };

        if (_currentPage == canonical) return;
        _currentPage = canonical;
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(CurrentPageTitle));
        OnPropertyChanged(nameof(IsHomePage));
        OnPropertyChanged(nameof(IsSearchPage));
        OnPropertyChanged(nameof(IsLibraryPage));
        OnPropertyChanged(nameof(IsSettingsPage));
    }

    // ---------------------------------------------------------------------
    // Connection, profile, greeting
    // ---------------------------------------------------------------------

    public bool IsConnected => _isConnected;
    public bool IsNotConnected => !_isConnected;

    public UserProfile? UserProfile => _userProfile;

    public string ProfileName => _userProfile?.DisplayName?.Trim() is { Length: > 0 } name
        ? name
        : (IsConnected ? "Spotify listener" : "Connect Spotify");

    public string ProfileInitial
    {
        get
        {
            var name = _userProfile?.DisplayName?.Trim();
            if (!string.IsNullOrEmpty(name)) return char.ToUpperInvariant(name[0]).ToString();
            return IsConnected ? "S" : "?";
        }
    }

    public string ProfilePlanText
    {
        get
        {
            if (IsDemoMode) return "Demo preview · Premium";
            if (!IsConnected) return "Unlock your library";
            return _userProfile?.IsPremium == true ? "Premium account" : "Spotify account";
        }
    }

    public string Greeting
    {
        get
        {
            var hour = DateTime.Now.Hour;
            if (hour < 5) return "Good night";
            if (hour < 12) return "Good morning";
            if (hour < 18) return "Good afternoon";
            return "Good evening";
        }
    }

    public string GreetingLine => $"{Greeting}, {_userProfile?.FirstName ?? "there"}";
    public string GreetingSubtitle => IsDemoMode
        ? "You are exploring a preview with original sample music."
        : "Ready when you are. Here is what has been playing lately.";

    private void SetConnected(bool connected)
    {
        if (_isConnected == connected) return;
        _isConnected = connected;
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsNotConnected));
        OnPropertyChanged(nameof(ProfileName));
        OnPropertyChanged(nameof(ProfileInitial));
        OnPropertyChanged(nameof(ProfilePlanText));
        OnPropertyChanged(nameof(GreetingLine));
        RaiseHomeFlags();
        RaiseLibraryFlags();
        RaiseSearchFlags();
    }

    private void SetProfile(UserProfile? profile)
    {
        _userProfile = profile;
        OnPropertyChanged(nameof(UserProfile));
        OnPropertyChanged(nameof(ProfileName));
        OnPropertyChanged(nameof(ProfileInitial));
        OnPropertyChanged(nameof(ProfilePlanText));
        OnPropertyChanged(nameof(GreetingLine));
    }

    // ---------------------------------------------------------------------
    // Home data and hero
    // ---------------------------------------------------------------------

    public bool IsHomeLoading
    {
        get => _isHomeLoading;
        private set
        {
            if (_isHomeLoading == value) return;
            _isHomeLoading = value;
            OnPropertyChanged();
            RaiseHomeFlags();
            RaiseLibraryFlags();
        }
    }

    public bool IsLibraryLoading
    {
        get => _isLibraryLoading;
        private set
        {
            if (_isLibraryLoading == value) return;
            _isLibraryLoading = value;
            OnPropertyChanged();
            RaiseLibraryFlags();
        }
    }

    public string HomeError
    {
        get => _homeError;
        private set
        {
            if (_homeError == value) return;
            _homeError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasHomeError));
        }
    }

    public bool HasHomeError => !string.IsNullOrWhiteSpace(_homeError);

    public List<Track> RecentlyPlayed
    {
        get => _recentlyPlayed;
        private set
        {
            _recentlyPlayed = value ?? new List<Track>();
            OnPropertyChanged();
            UpdateHero();
            RaiseHomeFlags();
            RaiseLibraryFlags();
        }
    }

    public List<Track> TopTracks
    {
        get => _topTracks;
        private set
        {
            _topTracks = value ?? new List<Track>();
            OnPropertyChanged();
            RaiseHomeFlags();
        }
    }

    public ObservableCollection<PlaylistSummary> Playlists
    {
        get => _playlists;
        private set
        {
            _playlists = value ?? new ObservableCollection<PlaylistSummary>();
            _homePlaylists = _playlists.Take(12).ToList();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HomePlaylists));
            RaiseHomeFlags();
            RaiseLibraryFlags();
        }
    }

    /// <summary>The first 12 playlists for the Home page (the Library shows all of them).</summary>
    public List<PlaylistSummary> HomePlaylists
    {
        get => _homePlaylists;
        private set
        {
            _homePlaylists = value ?? new List<PlaylistSummary>();
            OnPropertyChanged();
            RaiseHomeFlags();
        }
    }

    public ObservableCollection<Track> SavedTracks
    {
        get => _savedTracks;
        private set
        {
            _savedTracks = value ?? new ObservableCollection<Track>();
            OnPropertyChanged();
            OnPropertyChanged(nameof(SavedTracksCountText));
            RaiseLibraryFlags();
        }
    }

    /// <summary>True while more Liked Songs pages are loading in the background.</summary>
    public bool IsSavedTracksLoading
    {
        get => _isSavedTracksLoading;
        private set
        {
            if (_isSavedTracksLoading == value) return;
            _isSavedTracksLoading = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SavedTracksCountText));
        }
    }

    public string SavedTracksCountText
    {
        get
        {
            var count = _savedTracks.Count;
            var noun = count == 1 ? "song" : "songs";
            if (_isSavedTracksLoading && _savedTracksTotal > count)
                return $"{count} of {_savedTracksTotal} {noun} · loading more…";
            return $"{count} {noun}";
        }
    }

    public List<DeviceInfo> Devices
    {
        get => _devices;
        private set
        {
            _devices = value ?? new List<DeviceInfo>();
            OnPropertyChanged();
        }
    }

    public bool ShowEmptyHomeHero => IsConnected && !IsHomeLoading && !HeroHasTrack &&
                                      RecentlyPlayed.Count == 0 && TopTracks.Count == 0 && Playlists.Count == 0;

    private Track? HeroFallback => Player.HasTrack ? null : RecentlyPlayed.FirstOrDefault();

    public bool HeroHasTrack => Player.HasTrack || HeroFallback != null;
    public bool HeroIsNowPlaying => Player.HasTrack;
    public string HeroOverline => Player.HasTrack ? "NOW PLAYING" : "PICK UP WHERE YOU LEFT OFF";
    public string HeroTitle => Player.HasTrack ? Player.Title : HeroFallback?.Title ?? "Start listening";
    public string HeroArtist => Player.HasTrack ? Player.Artist : HeroFallback?.Artist ?? "";
    public string HeroAlbum => Player.HasTrack ? Player.Album : HeroFallback?.Album ?? "";
    public string HeroImageUrl => Player.HasTrack ? Player.AlbumArtUrl : HeroFallback?.AlbumArtUrl ?? "";
    public ImageSource? HeroImage => Player.HasTrack ? Player.AlbumArt : null;
    public bool HeroIsPlaying => Player.HasTrack && Player.IsPlaying;
    public bool HeroCanLike => Player.HasTrack && Player.CanLike;
    public bool HeroIsSaved => Player.HasTrack && Player.IsSaved;
    public double HeroProgress => Player.HasTrack ? Player.Progress : 0;
    public string HeroPositionText => Player.HasTrack ? Player.PositionText : "0:00";
    public string HeroDurationText => Player.HasTrack ? Player.DurationText : HeroFallback?.DurationText ?? "";
    public string HeroSourceBadge => Player.HasTrack && !string.IsNullOrWhiteSpace(Player.SourceBadge)
        ? Player.SourceBadge
        : "From your library";
    public bool HeroShowProgress => Player.HasTrack;

    private void UpdateHero()
    {
        OnPropertyChanged(nameof(HeroHasTrack));
        OnPropertyChanged(nameof(HeroIsNowPlaying));
        OnPropertyChanged(nameof(HeroOverline));
        OnPropertyChanged(nameof(HeroTitle));
        OnPropertyChanged(nameof(HeroArtist));
        OnPropertyChanged(nameof(HeroAlbum));
        OnPropertyChanged(nameof(HeroImageUrl));
        OnPropertyChanged(nameof(HeroImage));
        OnPropertyChanged(nameof(HeroIsPlaying));
        OnPropertyChanged(nameof(HeroCanLike));
        OnPropertyChanged(nameof(HeroIsSaved));
        OnPropertyChanged(nameof(HeroProgress));
        OnPropertyChanged(nameof(HeroPositionText));
        OnPropertyChanged(nameof(HeroDurationText));
        OnPropertyChanged(nameof(HeroSourceBadge));
        OnPropertyChanged(nameof(HeroShowProgress));
        OnPropertyChanged(nameof(ShowEmptyHomeHero));
    }

    private void RaiseHomeFlags()
    {
        OnPropertyChanged(nameof(ShowEmptyHomeHero));
    }

    // ---------------------------------------------------------------------
    // Library / playlist detail
    // ---------------------------------------------------------------------

    public ObservableCollection<Track> PlaylistTracks
    {
        get => _playlistTracks;
        private set
        {
            _playlistTracks = value ?? new ObservableCollection<Track>();
            OnPropertyChanged();
        }
    }

    public string LibraryTab => _libraryTab;

    public bool IsPlaylistsTab
    {
        get => _libraryTab == TabPlaylists;
        set { if (value) SelectLibraryTab(TabPlaylists); }
    }

    public bool IsLikedTab
    {
        get => _libraryTab == TabLiked;
        set { if (value) SelectLibraryTab(TabLiked); }
    }

    public bool IsRecentTab
    {
        get => _libraryTab == TabRecent;
        set { if (value) SelectLibraryTab(TabRecent); }
    }

    public PlaylistSummary? SelectedPlaylist => _selectedPlaylist;
    public bool IsPlaylistDetail => _selectedPlaylist != null;
    public bool IsPlaylistsGridVisible => _selectedPlaylist == null && _libraryTab == TabPlaylists;
    public bool IsLikedVisible => _selectedPlaylist == null && _libraryTab == TabLiked;
    public bool IsRecentVisible => _selectedPlaylist == null && _libraryTab == TabRecent;

    public bool IsPlaylistLoading
    {
        get => _isPlaylistLoading;
        private set
        {
            if (_isPlaylistLoading == value) return;
            _isPlaylistLoading = value;
            OnPropertyChanged();
        }
    }

    public bool ShowLibraryLoading => IsConnected && IsLibraryLoading && _selectedPlaylist == null &&
                                      Playlists.Count == 0 && SavedTracks.Count == 0 && RecentlyPlayed.Count == 0;

    public void SelectLibraryTab(string tab)
    {
        var canonical = tab?.Trim().ToLowerInvariant() switch
        {
            "liked" => TabLiked,
            "recent" => TabRecent,
            _ => TabPlaylists
        };

        _libraryTab = canonical;
        OnPropertyChanged(nameof(LibraryTab));
        OnPropertyChanged(nameof(IsPlaylistsTab));
        OnPropertyChanged(nameof(IsLikedTab));
        OnPropertyChanged(nameof(IsRecentTab));

        if (_selectedPlaylist != null)
        {
            _selectedPlaylist = null;
            _playlistLoadVersion++;
            OnPropertyChanged(nameof(SelectedPlaylist));
            PlaylistTracks = new ObservableCollection<Track>();
            IsPlaylistLoading = false;
        }

        RaiseLibraryFlags();
    }

    private void SetSelectedPlaylist(PlaylistSummary? playlist)
    {
        _selectedPlaylist = playlist;
        OnPropertyChanged(nameof(SelectedPlaylist));
        RaiseLibraryFlags();
    }

    private void RaiseLibraryFlags()
    {
        OnPropertyChanged(nameof(IsPlaylistDetail));
        OnPropertyChanged(nameof(IsPlaylistsGridVisible));
        OnPropertyChanged(nameof(IsLikedVisible));
        OnPropertyChanged(nameof(IsRecentVisible));
        OnPropertyChanged(nameof(ShowLibraryLoading));
    }

    private async Task OpenPlaylistAsync(PlaylistSummary? playlist)
    {
        if (playlist == null) return;
        NavigateTo(PageLibrary);
        SelectLibraryTab(TabPlaylists);
        SetSelectedPlaylist(playlist);
        PlaylistTracks = new ObservableCollection<Track>();
        await LoadPlaylistTracksAsync(playlist);
    }

    private async Task LoadPlaylistTracksAsync(PlaylistSummary playlist)
    {
        var version = ++_playlistLoadVersion;
        IsPlaylistLoading = true;
        try
        {
            if (IsDemoMode)
            {
                PlaylistTracks = new ObservableCollection<Track>(DemoData.GetPlaylistTracks(playlist));
                return;
            }

            // First page appears at once; the rest loads in the background so long playlists open fast.
            var first = await _services.Spotify.GetPlaylistTracksPageAsync(playlist.Id, 0, 50);
            if (version != _playlistLoadVersion || _selectedPlaylist?.Id != playlist.Id) return;
            PlaylistTracks = new ObservableCollection<Track>(first.Items);
            IsPlaylistLoading = false;

            // Page through the whole playlist. A small pause between pages keeps personal
            // Spotify apps inside their request budget.
            var next = first.HasMore ? first.NextOffset : -1;
            for (var guard = 0; guard < 2000 && next > 0; guard++)
            {
                if (version != _playlistLoadVersion || _selectedPlaylist?.Id != playlist.Id) return;
                await Task.Delay(300);
                if (version != _playlistLoadVersion || _selectedPlaylist?.Id != playlist.Id) return;
                var page = await WithRateLimitRetryAsync(
                    () => _services.Spotify.GetPlaylistTracksPageAsync(playlist.Id, next, 50),
                    () => version == _playlistLoadVersion && _selectedPlaylist?.Id == playlist.Id);
                if (version != _playlistLoadVersion || _selectedPlaylist?.Id != playlist.Id) return;
                if (page.Items.Count == 0) break;
                // Append in place so the list keeps its scroll position while more songs arrive.
                foreach (var track in page.Items) _playlistTracks.Add(track);
                next = page.HasMore && page.NextOffset > next ? page.NextOffset : -1;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SpotifyApiException ex) when (ex.IsQuotaExceeded)
        {
            Log.Warn("Playlist tracks stopped: Spotify app quota reached", ex);
            if (version == _playlistLoadVersion && _selectedPlaylist?.Id == playlist.Id)
                ShowToast("Spotify's limit for your app is reached for now. Some songs in this playlist did not load yet. Try again later.");
        }
        catch (Exception ex)
        {
            if (version == _playlistLoadVersion && _selectedPlaylist?.Id == playlist.Id)
            {
                if (_playlistTracks.Count == 0) PlaylistTracks = new ObservableCollection<Track>();
                ShowToast(Friendly(ex));
            }
        }
        finally
        {
            if (version == _playlistLoadVersion && _selectedPlaylist?.Id == playlist.Id)
            {
                IsPlaylistLoading = false;
            }
        }
    }

    private void ClosePlaylist()
    {
        _playlistLoadVersion++;
        SetSelectedPlaylist(null);
        PlaylistTracks = new ObservableCollection<Track>();
        IsPlaylistLoading = false;
    }

    // ---------------------------------------------------------------------
    // Search
    // ---------------------------------------------------------------------

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            value ??= "";
            if (_searchQuery == value) return;
            _searchQuery = value;
            OnPropertyChanged();
            RestartSearch();
        }
    }

    public SearchResults SearchResults
    {
        get => _searchResults;
        private set
        {
            _searchResults = value ?? new SearchResults();
            OnPropertyChanged();
        }
    }

    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (_isSearching == value) return;
            _isSearching = value;
            OnPropertyChanged();
            RaiseSearchFlags();
        }
    }

    public string SearchMessage
    {
        get => _searchMessage;
        private set
        {
            _searchMessage = value ?? "";
            OnPropertyChanged();
        }
    }

    public bool ShowSearchConnectPrompt => !IsConnected;
    public bool ShowSearchEmptyPrompt => IsConnected && string.IsNullOrWhiteSpace(SearchQuery);

    public IReadOnlyList<string> SearchSuggestions => IsDemoMode
        ? new[] { "Nova Hart", "Night Swim", "Afterglow", "Soft Focus", "Golden Hour" }
        : new[] { "Lo-fi beats", "Jazz", "Indie", "Focus", "Workout" };

    public bool HasSearchResults => IsConnected && !IsSearching && !string.IsNullOrWhiteSpace(SearchQuery) &&
                                    string.IsNullOrEmpty(SearchMessage) && _searchResults != null && !_searchResults.IsEmpty;

    public bool ShowSearchNoResults => IsConnected && !IsSearching && !string.IsNullOrWhiteSpace(SearchQuery) &&
                                       string.IsNullOrEmpty(SearchMessage) && (_searchResults == null || _searchResults.IsEmpty);

    public bool ShowSearchError => !IsSearching && !string.IsNullOrWhiteSpace(SearchQuery) &&
                                   !string.IsNullOrEmpty(SearchMessage);

    private void RaiseSearchFlags()
    {
        OnPropertyChanged(nameof(ShowSearchConnectPrompt));
        OnPropertyChanged(nameof(ShowSearchEmptyPrompt));
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(ShowSearchNoResults));
        OnPropertyChanged(nameof(ShowSearchError));
    }

    private void RestartSearch()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var token = cts.Token;

        SearchMessage = "";
        var query = _searchQuery.Trim();
        if (query.Length == 0)
        {
            SearchResults = new SearchResults();
            IsSearching = false;
            RaiseSearchFlags();
            return;
        }

        IsSearching = true;
        RaiseSearchFlags();
        _ = SearchAfterDelayAsync(query, token);
    }

    private async Task SearchAfterDelayAsync(string query, CancellationToken token)
    {
        try
        {
            await Task.Delay(350, token);
            if (token.IsCancellationRequested) return;

            SearchResults results;
            if (IsDemoMode)
            {
                results = DemoData.Search(query);
            }
            else if (!IsConnected)
            {
                results = new SearchResults();
            }
            else
            {
                results = await _services.Spotify.SearchAsync(query, token) ?? new SearchResults();
            }

            if (token.IsCancellationRequested) return;
            SearchResults = results;
            SearchMessage = "";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested) return;
            SearchResults = new SearchResults();
            SearchMessage = Friendly(ex);
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                IsSearching = false;
                RaiseSearchFlags();
            }
        }
    }

    private void ResetSearchState()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        SearchResults = new SearchResults();
        SearchMessage = "";
        IsSearching = false;
        RaiseSearchFlags();
    }

    // ---------------------------------------------------------------------
    // Startup and loading
    // ---------------------------------------------------------------------

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            await _services.InitializationTask;
        }
        catch (Exception ex)
        {
            Log.Warn("Service initialization task failed", ex);
        }

        Player.PropertyChanged += OnPlayerPropertyChanged;
        _services.Auth.AuthStateChanged += OnAuthStateChanged;
        _services.Playback.UserMessage += OnPlaybackUserMessage;
        _services.Settings.Changed += OnSettingsChanged;
        _services.Engine.StatusChanged += OnEngineStatusChanged;
        _lastAudioKeysRefused = _services.Engine.AudioKeysRefused;

        if (IsDemoMode)
        {
            SetConnected(true);
            SetProfile(DemoData.Profile);
            RecentlyPlayed = DemoData.RecentlyPlayed.ToList();
            TopTracks = DemoData.TopTracks.ToList();
            Playlists = new ObservableCollection<PlaylistSummary>(DemoData.Playlists);
            SavedTracks = new ObservableCollection<Track>(DemoData.SavedTracks);
            Devices = CloneDevices(DemoData.Devices);
            UpdateHero();
            RaiseHomeFlags();
            RaiseLibraryFlags();
            RaiseSearchFlags();
            return;
        }

        var connected = _services.Auth.IsFullyConnected;
        SetConnected(connected);
        if (connected)
        {
            await LoadAccountDataAsync();
        }
        else
        {
            UpdateHero();
            RaiseHomeFlags();
        }
    }

    private async Task LoadAccountDataAsync()
    {
        var version = Interlocked.Increment(ref _loadVersion);
        // A new load supersedes older background paging; that paging will not clear this flag.
        IsSavedTracksLoading = false;
        IsHomeLoading = true;
        IsLibraryLoading = true;
        HomeError = "";

        try
        {
            var profileTask = TryLoadAsync(() => _services.Spotify.GetProfileAsync());
            var recentTask = TryLoadAsync(() => _services.Spotify.GetRecentlyPlayedAsync(8));
            var topTask = TryLoadAsync(() => _services.Spotify.GetTopTracksAsync(8));
            var playlistsTask = TryLoadAsync(() => _services.Spotify.GetPlaylistsPageAsync(0, 50));
            var savedTask = TryLoadAsync(() => _services.Spotify.GetSavedTracksPageAsync(0, 50));

            await Task.WhenAll(profileTask, recentTask, topTask, playlistsTask, savedTask);

            if (version != _loadVersion) return;

            var errors = new[]
            {
                profileTask.Result.Error,
                recentTask.Result.Error,
                topTask.Result.Error,
                playlistsTask.Result.Error,
                savedTask.Result.Error
            };
            var firstError = errors.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));

            if (profileTask.Result.Value != null) SetProfile(profileTask.Result.Value);
            RecentlyPlayed = recentTask.Result.Value ?? new List<Track>();
            TopTracks = topTask.Result.Value ?? new List<Track>();
            var firstPlaylists = playlistsTask.Result.Value;
            Playlists = new ObservableCollection<PlaylistSummary>(firstPlaylists?.Items ?? new List<PlaylistSummary>());
            var firstSaved = savedTask.Result.Value;
            _savedTracksTotal = firstSaved?.Total ?? 0;
            SavedTracks = new ObservableCollection<Track>(firstSaved?.Items ?? new List<Track>());

            HomeError = firstError == null ? "" : firstError + " Pull refresh to try again.";

            // Pages after the first load in the background: big libraries show up fast and complete.
            _savedTracksLoadingTask = LoadRemainingSavedTracksAsync(version, firstSaved);
            _ = LoadRemainingPlaylistsAsync(version, firstPlaylists);
        }
        catch (Exception ex)
        {
            if (version == _loadVersion) HomeError = Friendly(ex);
            Log.Warn("Loading account data failed", ex);
        }
        finally
        {
            if (version == _loadVersion)
            {
                IsHomeLoading = false;
                IsLibraryLoading = false;
                UpdateHero();
                RaiseHomeFlags();
                RaiseLibraryFlags();
            }
        }
    }

    private async Task LoadRemainingSavedTracksAsync(int version, PagedResult<Track>? first)
    {
        if (first is not { HasMore: true } || IsDemoMode) return;
        try
        {
            IsSavedTracksLoading = true;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var track in _savedTracks) seen.Add(track.Uri.Length > 0 ? track.Uri : track.Id);

            var next = first.NextOffset;
            for (var guard = 0; guard < 2000 && next > 0 && version == _loadVersion; guard++)
            {
                await Task.Delay(350);
                if (version != _loadVersion) return;
                var page = await WithRateLimitRetryAsync(
                    () => _services.Spotify.GetSavedTracksPageAsync(next, 50),
                    () => version == _loadVersion);
                if (version != _loadVersion) return;
                var totalBefore = _savedTracksTotal;
                if (page.Total > 0) _savedTracksTotal = page.Total;

                // Append in place so the virtualized list keeps its scroll position while it grows.
                var added = 0;
                foreach (var track in page.Items)
                {
                    var key = track.Uri.Length > 0 ? track.Uri : track.Id;
                    if (seen.Add(key))
                    {
                        _savedTracks.Add(track);
                        added++;
                    }
                }
                if (added > 0 || _savedTracksTotal != totalBefore) OnPropertyChanged(nameof(SavedTracksCountText));

                if (page.Items.Count == 0) break;
                next = page.HasMore && page.NextOffset > next ? page.NextOffset : -1;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SpotifyApiException ex) when (ex.IsQuotaExceeded)
        {
            Log.Warn("Loading more Liked Songs stopped: Spotify app quota reached", ex);
            if (version == _loadVersion)
                HomeError = "Spotify's limit for your app is reached for now. Some liked songs did not load yet. Try again later.";
        }
        catch (Exception ex)
        {
            Log.Warn("Loading more Liked Songs failed", ex);
        }
        finally
        {
            if (version == _loadVersion) IsSavedTracksLoading = false;
        }
    }

    private async Task LoadRemainingPlaylistsAsync(int version, PagedResult<PlaylistSummary>? first)
    {
        if (first is not { HasMore: true } || IsDemoMode) return;
        try
        {
            var all = new List<PlaylistSummary>(_playlists);
            var seenIds = new HashSet<string>(all.Select(p => p.Id), StringComparer.Ordinal);
            var next = first.NextOffset;
            for (var guard = 0; guard < 1000 && next > 0 && version == _loadVersion; guard++)
            {
                await Task.Delay(300);
                if (version != _loadVersion) return;
                var page = await WithRateLimitRetryAsync(
                    () => _services.Spotify.GetPlaylistsPageAsync(next, 50),
                    () => version == _loadVersion);
                if (version != _loadVersion) return;
                var added = 0;
                foreach (var playlist in page.Items)
                {
                    if (seenIds.Add(playlist.Id))
                    {
                        _playlists.Add(playlist);
                        added++;
                    }
                }
                if (added > 0 && _homePlaylists.Count < 12 && _playlists.Count > _homePlaylists.Count)
                {
                    HomePlaylists = _playlists.Take(12).ToList();
                }
                if (page.Items.Count == 0) break;
                next = page.HasMore && page.NextOffset > next ? page.NextOffset : -1;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SpotifyApiException ex) when (ex.IsQuotaExceeded)
        {
            Log.Warn("Loading more playlists stopped: Spotify app quota reached", ex);
            if (version == _loadVersion)
                HomeError = "Spotify's limit for your app is reached for now. Some playlists did not load yet. Try again later.";
        }
        catch (Exception ex)
        {
            Log.Warn("Loading more playlists failed", ex);
        }
    }

    /// <summary>Waits out a short Spotify rate limit and repeats the same page instead of ending the list early.</summary>
    private static async Task<T> WithRateLimitRetryAsync<T>(Func<Task<T>> call, Func<bool> stillWanted)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (SpotifyApiException ex) when (ex.StatusCode == 429 && !ex.IsQuotaExceeded && attempt < 3)
            {
                if (!stillWanted()) throw new OperationCanceledException();
                var wait = TimeSpan.FromSeconds(Math.Clamp(ex.RetryAfterSeconds, 1, 30));
                Log.Info($"Spotify asked Goatify to slow down; waiting {wait.TotalSeconds:0} s before the next page.");
                await Task.Delay(wait);
                if (!stillWanted()) throw new OperationCanceledException();
            }
        }
    }

    private static async Task<(T? Value, string? Error)> TryLoadAsync<T>(Func<Task<T>> factory)
    {
        try
        {
            return (await factory(), null);
        }
        catch (Exception ex)
        {
            Log.Warn("Spotify library request failed", ex);
            return (default, Friendly(ex));
        }
    }

    private void OnAuthStateChanged(object? sender, EventArgs e)
    {
        RunOnUi(async () =>
        {
            if (IsDemoMode || !_initialized) return;
            try
            {
                var connected = _services.Auth.IsFullyConnected;
                if (connected)
                {
                    SetConnected(true);
                    await LoadAccountDataAsync();
                    if (!string.IsNullOrWhiteSpace(SearchQuery)) RestartSearch();
                }
                else
                {
                    SetConnected(false);
                    ClearAccountData();
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Auth state refresh failed", ex);
            }
        });
    }

    private void ClearAccountData()
    {
        Interlocked.Increment(ref _loadVersion);
        _playlistLoadVersion++;
        _savedTracksTotal = 0;
        _savedTracksLoadingTask = Task.CompletedTask;
        IsSavedTracksLoading = false;
        IsHomeLoading = false;
        IsLibraryLoading = false;
        HomeError = "";
        SetProfile(null);
        RecentlyPlayed = new List<Track>();
        TopTracks = new List<Track>();
        Playlists = new ObservableCollection<PlaylistSummary>();
        SavedTracks = new ObservableCollection<Track>();
        Devices = new List<DeviceInfo>();
        _selectedPlaylist = null;
        OnPropertyChanged(nameof(SelectedPlaylist));
        PlaylistTracks = new ObservableCollection<Track>();
        IsPlaylistLoading = false;
        _libraryTab = TabPlaylists;
        OnPropertyChanged(nameof(LibraryTab));
        OnPropertyChanged(nameof(IsPlaylistsTab));
        OnPropertyChanged(nameof(IsLikedTab));
        OnPropertyChanged(nameof(IsRecentTab));
        ResetSearchState();
        UpdateHero();
        RaiseHomeFlags();
        RaiseLibraryFlags();
    }

    private async Task RefreshCurrentAsync()
    {
        if (IsDemoMode)
        {
            RecentlyPlayed = DemoData.RecentlyPlayed.ToList();
            TopTracks = DemoData.TopTracks.ToList();
            Playlists = new ObservableCollection<PlaylistSummary>(DemoData.Playlists);
            SavedTracks = new ObservableCollection<Track>(DemoData.SavedTracks);
            Devices = CloneDevices(DemoData.Devices);
            UpdateHero();
            RaiseHomeFlags();
            RaiseLibraryFlags();
            if (_selectedPlaylist != null) await LoadPlaylistTracksAsync(_selectedPlaylist);
            return;
        }

        if (!IsConnected) return;
        await LoadAccountDataAsync();
        if (_selectedPlaylist != null) await LoadPlaylistTracksAsync(_selectedPlaylist);
    }

    // ---------------------------------------------------------------------
    // Playback commands
    // ---------------------------------------------------------------------

    private async Task CycleRepeatAsync()
    {
        var next = Player.Repeat switch
        {
            RepeatMode.Off => RepeatMode.Context,
            RepeatMode.Context => RepeatMode.Track,
            _ => RepeatMode.Off
        };
        await _services.Playback.SetRepeatAsync(next);
    }

    private async Task HeroPrimaryAsync()
    {
        if (Player.HasTrack)
        {
            await _services.Playback.PlayPauseAsync();
            return;
        }

        if (RecentlyPlayed.Count > 0)
        {
            await _services.Playback.PlayTrackListAsync(RecentlyPlayed, 0);
            return;
        }

        NavigateTo(PageSearch);
    }

    public async Task SeekAsync(int positionMs)
    {
        await _services.Playback.SeekAsync(positionMs);
    }

    public async Task SetVolumeAsync(int percent)
    {
        await _services.Playback.SetVolumeAsync(percent);
    }

    private async Task EnsureSavedTracksLoadedAsync()
    {
        var pending = _savedTracksLoadingTask;
        if (pending is { IsCompleted: false })
        {
            ShowToast("Loading the rest of your Liked Songs…");
            try { await pending; } catch { /* Handled while loading. */ }
        }
    }

    private async Task PlayLikedAsync()
    {
        await EnsureSavedTracksLoadedAsync();
        if (SavedTracks.Count == 0) return;
        await _services.Playback.PlayTrackListAsync(SavedTracks, 0);
    }

    private async Task ShuffleLikedAsync()
    {
        await EnsureSavedTracksLoadedAsync();
        if (SavedTracks.Count == 0) return;
        var shuffled = SavedTracks.OrderBy(_ => Random.Shared.Next()).ToList();
        await _services.Playback.PlayTrackListAsync(shuffled, 0);
    }

    private async Task PlayFromListAsync(IReadOnlyList<Track>? list, Track? track)
    {
        if (track == null || list == null || list.Count == 0) return;
        var index = 0;
        for (var i = 0; i < list.Count; i++)
        {
            var candidate = list[i];
            if (ReferenceEquals(candidate, track) ||
                (!string.IsNullOrEmpty(track.Id) && candidate.Id == track.Id && candidate.Uri == track.Uri))
            {
                index = i;
                break;
            }
        }
        await _services.Playback.PlayTrackListAsync(list, index);
    }

    private async Task PlayPlaylistAsync(PlaylistSummary? playlist)
    {
        if (playlist == null) return;
        if (IsDemoMode)
        {
            var tracks = DemoData.GetPlaylistTracks(playlist);
            await _services.Playback.PlayTrackListAsync(tracks, 0);
            return;
        }
        await _services.Playback.PlayContextAsync(playlist.Uri);
    }

    private async Task PlayAlbumAsync(AlbumSummary? album)
    {
        if (album == null) return;
        if (IsDemoMode)
        {
            var tracks = DemoData.Tracks.Where(t => t.Album == album.Name || t.Artist == album.Artist).ToList();
            if (tracks.Count == 0) tracks = DemoData.Tracks.Take(6).ToList();
            await _services.Playback.PlayTrackListAsync(tracks, 0);
            return;
        }
        await _services.Playback.PlayContextAsync(album.Uri);
    }

    private async Task PlayArtistAsync(ArtistSummary? artist)
    {
        if (artist == null) return;
        if (IsDemoMode)
        {
            var tracks = DemoData.Tracks.Where(t => t.Artist == artist.Name).ToList();
            if (tracks.Count == 0) tracks = DemoData.Tracks.Take(6).ToList();
            await _services.Playback.PlayTrackListAsync(tracks, 0);
            return;
        }
        await _services.Playback.PlayContextAsync(artist.Uri);
    }

    private void OpenSpotify()
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "spotify:", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn("Could not launch Spotify", ex);
            ShowToast("Could not open the Spotify desktop app. Check that it is installed.");
        }
    }

    // ---------------------------------------------------------------------
    // Devices
    // ---------------------------------------------------------------------

    public async Task LoadDevicesAsync()
    {
        if (IsDemoMode)
        {
            Devices = CloneDevices(DemoData.Devices);
            return;
        }
        if (!IsConnected) return;

        try
        {
            var list = await _services.Spotify.GetDevicesAsync();
            Devices = list ?? new List<DeviceInfo>();
        }
        catch (Exception ex)
        {
            Log.Warn("Loading devices failed", ex);
            ShowToast(Friendly(ex));
        }
    }

    private async Task TransferDeviceAsync(DeviceInfo? device)
    {
        if (device == null) return;

        if (IsDemoMode)
        {
            var wasActive = device.IsActive;
            Devices = Devices.Select(d => new DeviceInfo
            {
                Id = d.Id,
                Name = d.Name,
                Type = d.Type,
                IsRestricted = d.IsRestricted,
                VolumePercent = d.VolumePercent,
                IsActive = d.Id == device.Id
            }).ToList();
            ShowToast(wasActive ? $"{device.DisplayName} is already playing." : $"Playback moved to {device.DisplayName}.");
            return;
        }

        if (!IsConnected) return;
        if (device.IsActive)
        {
            ShowToast($"{device.DisplayName} is already active.");
            return;
        }

        await _services.Playback.TransferToDeviceAsync(device);
        await LoadDevicesAsync();
    }

    private static List<DeviceInfo> CloneDevices(IEnumerable<DeviceInfo> source)
        => source.Select(d => new DeviceInfo
        {
            Id = d.Id,
            Name = d.Name,
            Type = d.Type,
            IsActive = d.IsActive,
            IsRestricted = d.IsRestricted,
            VolumePercent = d.VolumePercent
        }).ToList();

    // ---------------------------------------------------------------------
    // Events, toast, helpers
    // ---------------------------------------------------------------------

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerState.PositionMs) or nameof(PlayerState.Progress) or nameof(PlayerState.PositionText))
        {
            OnPropertyChanged(nameof(HeroProgress));
            OnPropertyChanged(nameof(HeroPositionText));
            return;
        }

        UpdateHero();
    }

    private void OnPlaybackUserMessage(object? sender, string message)
    {
        RunOnUi(() => ShowToast(message));
    }

    // ------------------------------------------------------------------
    // Spotify Soloist notice
    // ------------------------------------------------------------------

    /// <summary>True when Spotify refuses the built-in player's audio key and Soloist is not set up yet.</summary>
    public bool ShowSoloistNotice => !IsDemoMode && !_soloistNoticeDismissed && _services.Engine.AudioKeysRefused && !_services.Soloist.IsReady;

    private void OnEngineStatusChanged(object? sender, EventArgs e)
    {
        var refused = _services.Engine.AudioKeysRefused;
        RunOnUi(() =>
        {
            if (!refused)
            {
                _lastAudioKeysRefused = false;
            }
            else if (!_lastAudioKeysRefused)
            {
                // A new refusal brings the notice back even if it was dismissed before.
                _lastAudioKeysRefused = true;
                _soloistNoticeDismissed = false;
            }
            OnPropertyChanged(nameof(ShowSoloistNotice));
        });
    }

    private void DismissSoloistNotice()
    {
        _soloistNoticeDismissed = true;
        OnPropertyChanged(nameof(ShowSoloistNotice));
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        RunOnUi(() => OnPropertyChanged(nameof(ShowEffects)));
    }

    private void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _toastMessage = message;
        OnPropertyChanged(nameof(ToastMessage));
        _hasToast = true;
        OnPropertyChanged(nameof(HasToast));
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    public string ToastMessage => _toastMessage;
    public bool HasToast => _hasToast;

    private static string Friendly(Exception ex)
    {
        if (ex is SpotifyApiException api && !string.IsNullOrWhiteSpace(api.FriendlyMessage))
            return api.FriendlyMessage;
        if (ex is OperationCanceledException or TaskCanceledException)
            return "Spotify took too long to answer. Try again.";
        if (ex is System.Net.Http.HttpRequestException)
            return "Could not reach Spotify. Check your internet connection.";
        if (ex is SpotifyApiException { IsNoActiveDevice: true })
            return "No active Spotify device. Open Spotify, start a song, then try again.";
        if (ex is SpotifyApiException { IsPremiumRequired: true })
            return "Spotify Premium is required for that action.";
        return "Spotify did not answer as expected. Try again in a moment.";
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    // ---------------------------------------------------------------------
    // Commands
    // ---------------------------------------------------------------------

    public ICommand NavigateCommand { get; }
    public ICommand DismissSoloistNoticeCommand { get; }
    public ICommand ConnectSpotifyCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand PlayPauseCommand { get; }
    public ICommand NextCommand { get; }
    public ICommand PreviousCommand { get; }
    public ICommand ToggleShuffleCommand { get; }
    public ICommand CycleRepeatCommand { get; }
    public ICommand LikeCommand { get; }
    public ICommand HeroPrimaryCommand { get; }
    public ICommand PlayRecentTrackCommand { get; }
    public ICommand PlayTopTrackCommand { get; }
    public ICommand PlaySearchTrackCommand { get; }
    public ICommand PlaySavedTrackCommand { get; }
    public ICommand PlayLikedCommand { get; }
    public ICommand ShuffleLikedCommand { get; }
    public ICommand PlayPlaylistTrackCommand { get; }
    public ICommand PlayPlaylistCommand { get; }
    public ICommand OpenPlaylistCommand { get; }
    public ICommand ClosePlaylistCommand { get; }
    public ICommand PlayAlbumCommand { get; }
    public ICommand PlayArtistCommand { get; }
    public ICommand RetrySearchCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand SearchSuggestionCommand { get; }
    public ICommand TransferDeviceCommand { get; }
    public ICommand OpenSpotifyCommand { get; }
}
