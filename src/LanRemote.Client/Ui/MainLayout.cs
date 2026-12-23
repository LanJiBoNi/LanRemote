namespace LanRemote.Client.Ui;

/// <summary>
/// 主窗口的界面定义（XAML 字符串，运行时用 XamlReader 解析）。
/// 用 XAML 而不是手写对象树，是为了主题、控件模板和状态样式能集中维护。
/// </summary>
internal static class MainLayout
{
    public const string Xaml = """
<Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
      Background="#0A0D12">
  <Grid.Resources>
    <SolidColorBrush x:Key="BgBrush" Color="#0A0D12"/>
    <SolidColorBrush x:Key="PanelBrush" Color="#121721"/>
    <SolidColorBrush x:Key="Panel2Brush" Color="#1A212C"/>
    <SolidColorBrush x:Key="StrokeBrush" Color="#232B38"/>
    <SolidColorBrush x:Key="TextBrush" Color="#E9EEF7"/>
    <SolidColorBrush x:Key="MutedBrush" Color="#8C97A9"/>
    <!-- 说明文字专用：比 MutedBrush 亮一档，10px 白字压在深底上不再糊成一片 -->
    <SolidColorBrush x:Key="CaptionBrush" Color="#A7B3C6"/>
    <SolidColorBrush x:Key="AccentBrush" Color="#4C8DFF"/>
    <SolidColorBrush x:Key="AccentHoverBrush" Color="#6AA0FF"/>
    <SolidColorBrush x:Key="GreenBrush" Color="#3ED598"/>
    <SolidColorBrush x:Key="DangerBrush" Color="#FF6161"/>
    <SolidColorBrush x:Key="AccentSoftBrush" Color="#1E2A40"/>
    <SolidColorBrush x:Key="HairBrush" Color="#1B222D"/>

    <Style x:Key="Input" TargetType="TextBox">
      <Setter Property="Background" Value="{StaticResource Panel2Brush}"/>
      <Setter Property="Foreground" Value="{StaticResource TextBrush}"/>
      <Setter Property="BorderBrush" Value="{StaticResource StrokeBrush}"/>
      <Setter Property="CaretBrush" Value="{StaticResource TextBrush}"/>
      <Setter Property="FontSize" Value="13"/>
      <Setter Property="VerticalContentAlignment" Value="Center"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="TextBox">
            <Border x:Name="Bd" Background="{TemplateBinding Background}"
                    BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="1" CornerRadius="8">
              <ScrollViewer x:Name="PART_ContentHost" Margin="9,0" VerticalAlignment="Center"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsKeyboardFocused" Value="True">
                <Setter TargetName="Bd" Property="BorderBrush" Value="{StaticResource AccentBrush}"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <Style x:Key="Primary" TargetType="Button">
      <Setter Property="Foreground" Value="White"/>
      <Setter Property="FontSize" Value="13"/>
      <Setter Property="FontWeight" Value="SemiBold"/>
      <Setter Property="Padding" Value="16,7"/>
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="Background">
        <Setter.Value>
          <LinearGradientBrush StartPoint="0,0" EndPoint="0,1">
            <GradientStop Color="#5E9BFF" Offset="0"/>
            <GradientStop Color="#3C7BF2" Offset="1"/>
          </LinearGradientBrush>
        </Setter.Value>
      </Setter>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="Button">
            <Border x:Name="Bd" Background="{TemplateBinding Background}" CornerRadius="8">
              <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"
                                Margin="{TemplateBinding Padding}"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True">
                <Setter TargetName="Bd" Property="Background">
                  <Setter.Value>
                    <LinearGradientBrush StartPoint="0,0" EndPoint="0,1">
                      <GradientStop Color="#78ADFF" Offset="0"/>
                      <GradientStop Color="#4B89FF" Offset="1"/>
                    </LinearGradientBrush>
                  </Setter.Value>
                </Setter>
              </Trigger>
              <Trigger Property="IsPressed" Value="True">
                <Setter TargetName="Bd" Property="Opacity" Value="0.82"/>
              </Trigger>
              <Trigger Property="IsEnabled" Value="False">
                <Setter TargetName="Bd" Property="Opacity" Value="0.38"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <Style x:Key="Ghost" TargetType="Button">
      <!-- 次级按钮：底色要比卡片明显亮一档、边框要看得见，否则白字浮在黑底上像一行散字 -->
      <Setter Property="Background" Value="#26313F"/>
      <Setter Property="Foreground" Value="#F1F5FC"/>
      <Setter Property="FontSize" Value="13"/>
      <Setter Property="Padding" Value="14,7"/>
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="Button">
            <Border x:Name="Bd" Background="{TemplateBinding Background}" CornerRadius="8"
                    BorderBrush="#3C4A5E" BorderThickness="1">
              <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"
                                Margin="{TemplateBinding Padding}"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="#2E3B4C"/>
                <Setter TargetName="Bd" Property="BorderBrush" Value="#54657F"/>
              </Trigger>
              <Trigger Property="IsPressed" Value="True">
                <Setter TargetName="Bd" Property="Opacity" Value="0.8"/>
              </Trigger>
              <Trigger Property="IsEnabled" Value="False">
                <Setter TargetName="Bd" Property="Opacity" Value="0.38"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <Style x:Key="Danger" TargetType="Button" BasedOn="{StaticResource Ghost}">
      <Setter Property="Background" Value="#2A1A1F"/>
      <Setter Property="Foreground" Value="{StaticResource DangerBrush}"/>
      <Setter Property="FontWeight" Value="Normal"/>
    </Style>

    <Style x:Key="ComboItem" TargetType="ComboBoxItem">
      <Setter Property="Foreground" Value="{StaticResource TextBrush}"/>
      <Setter Property="Padding" Value="10,6"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="ComboBoxItem">
            <Border x:Name="Bd" Background="Transparent" CornerRadius="5" Margin="3,1">
              <ContentPresenter Margin="{TemplateBinding Padding}"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsHighlighted" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="#2A3140"/>
              </Trigger>
              <Trigger Property="IsSelected" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="#26374F"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <Style x:Key="Combo" TargetType="ComboBox">
      <Setter Property="Foreground" Value="{StaticResource TextBrush}"/>
      <Setter Property="Background" Value="{StaticResource Panel2Brush}"/>
      <Setter Property="FontSize" Value="13"/>
      <Setter Property="Height" Value="32"/>
      <Setter Property="ItemContainerStyle" Value="{StaticResource ComboItem}"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="ComboBox">
            <Grid>
              <ToggleButton Focusable="False" ClickMode="Press"
                            IsChecked="{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}">
                <ToggleButton.Template>
                  <ControlTemplate TargetType="ToggleButton">
                    <Border x:Name="Bd" Background="{StaticResource Panel2Brush}"
                            BorderBrush="{StaticResource StrokeBrush}" BorderThickness="1" CornerRadius="8">
                      <Grid>
                        <Grid.ColumnDefinitions>
                          <ColumnDefinition Width="*"/>
                          <ColumnDefinition Width="20"/>
                        </Grid.ColumnDefinitions>
                        <ContentPresenter Grid.Column="0" Margin="10,0,0,0" VerticalAlignment="Center"
                                          TextElement.Foreground="{StaticResource TextBrush}"
                                          TextElement.FontSize="13"
                                          Content="{Binding SelectionBoxItem, RelativeSource={RelativeSource AncestorType=ComboBox}}" />
                        <Path Grid.Column="1" Data="M0,0 L4,4 L8,0" Stroke="{StaticResource MutedBrush}"
                              StrokeThickness="1.4" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                      </Grid>
                    </Border>
                    <ControlTemplate.Triggers>
                      <Trigger Property="IsMouseOver" Value="True">
                        <Setter TargetName="Bd" Property="BorderBrush" Value="#3A4553"/>
                      </Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate>
                </ToggleButton.Template>
              </ToggleButton>
              <Popup IsOpen="{TemplateBinding IsDropDownOpen}" Placement="Bottom" AllowsTransparency="True"
                     Focusable="False" PopupAnimation="Fade">
                <Border Background="{StaticResource Panel2Brush}" BorderBrush="{StaticResource StrokeBrush}"
                        BorderThickness="1" CornerRadius="8" Margin="0,4,0,0"
                        MinWidth="{Binding ActualWidth, RelativeSource={RelativeSource TemplatedParent}}">
                  <ScrollViewer MaxHeight="260">
                    <StackPanel IsItemsHost="True" Margin="0,3"/>
                  </ScrollViewer>
                </Border>
              </Popup>
            </Grid>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <Style x:Key="Switch" TargetType="ToggleButton">
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="ToggleButton">
            <Grid Width="46" Height="26" Background="Transparent">
              <Border x:Name="Track" CornerRadius="13" Background="#252E3B"
                      BorderBrush="#2E3846" BorderThickness="1"/>
              <Ellipse x:Name="Knob" Width="18" Height="18" Fill="#7E8A9C"
                       HorizontalAlignment="Left" Margin="4,0,0,0"/>
            </Grid>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True">
                <Setter TargetName="Track" Property="BorderBrush" Value="#3B4757"/>
              </Trigger>
              <Trigger Property="IsChecked" Value="True">
                <Setter TargetName="Track" Property="Background" Value="{StaticResource AccentBrush}"/>
                <Setter TargetName="Track" Property="BorderBrush" Value="{StaticResource AccentHoverBrush}"/>
                <Setter TargetName="Knob" Property="Fill" Value="White"/>
                <Setter TargetName="Knob" Property="HorizontalAlignment" Value="Right"/>
                <Setter TargetName="Knob" Property="Margin" Value="0,0,4,0"/>
              </Trigger>
              <Trigger Property="IsEnabled" Value="False">
                <Setter Property="Opacity" Value="0.4"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <Style x:Key="Segment" TargetType="ToggleButton">
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="FontSize" Value="12.5"/>
      <Setter Property="Foreground" Value="{StaticResource MutedBrush}"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="ToggleButton">
            <Border x:Name="Bd" Background="Transparent" BorderBrush="Transparent" BorderThickness="1"
                    CornerRadius="8" Padding="10,7" Margin="2">
              <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="#1B222D"/>
                <Setter Property="Foreground" Value="#B9C3D3"/>
              </Trigger>
              <Trigger Property="IsChecked" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="{StaticResource AccentSoftBrush}"/>
                <Setter TargetName="Bd" Property="BorderBrush" Value="#2C3F5E"/>
                <Setter Property="Foreground" Value="{StaticResource TextBrush}"/>
                <Setter Property="FontWeight" Value="SemiBold"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <!-- 信息面板位置选择：四角贴边，比 Segment 更紧凑，四个能塞进一行 -->
    <Style x:Key="MiniSegment" TargetType="ToggleButton">
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="FontSize" Value="11.5"/>
      <Setter Property="Foreground" Value="{StaticResource MutedBrush}"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="ToggleButton">
            <Border x:Name="Bd" Background="#131A24" BorderBrush="#1F2733" BorderThickness="1"
                    CornerRadius="7" Padding="4,6" Margin="2,0">
              <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="#1B222D"/>
                <Setter Property="Foreground" Value="#B9C3D3"/>
              </Trigger>
              <Trigger Property="IsChecked" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="{StaticResource AccentSoftBrush}"/>
                <Setter TargetName="Bd" Property="BorderBrush" Value="#2C3F5E"/>
                <Setter Property="Foreground" Value="{StaticResource TextBrush}"/>
                <Setter Property="FontWeight" Value="SemiBold"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <!-- 透明度滑杆：细轨 + 圆点，填充条宽度由代码按比例设置 -->
    <Style x:Key="SlimSlider" TargetType="Slider">
      <Setter Property="Height" Value="16"/>
      <Setter Property="IsMoveToPointEnabled" Value="True"/>
      <Setter Property="Focusable" Value="False"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="Slider">
            <Grid x:Name="TrackHost" VerticalAlignment="Center">
              <Border Height="4" CornerRadius="2" Background="#232B38"/>
              <Border x:Name="FillBar" Height="4" CornerRadius="2" HorizontalAlignment="Left"
                      Background="{StaticResource AccentBrush}" Width="0"/>
              <Track x:Name="PART_Track">
                <Track.DecreaseRepeatButton>
                  <RepeatButton Command="Slider.DecreaseLarge" Opacity="0" Focusable="False"/>
                </Track.DecreaseRepeatButton>
                <Track.IncreaseRepeatButton>
                  <RepeatButton Command="Slider.IncreaseLarge" Opacity="0" Focusable="False"/>
                </Track.IncreaseRepeatButton>
                <Track.Thumb>
                  <Thumb Width="12" Height="12" Cursor="Hand">
                    <Thumb.Template>
                      <ControlTemplate TargetType="Thumb">
                        <Grid Width="12" Height="12">
                          <Ellipse Fill="#0A0D12" Width="12" Height="12"/>
                          <Ellipse Fill="{StaticResource AccentBrush}" Width="9" Height="9"/>
                        </Grid>
                      </ControlTemplate>
                    </Thumb.Template>
                  </Thumb>
                </Track.Thumb>
              </Track>
            </Grid>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <Style x:Key="ListItem" TargetType="ListBoxItem">
      <Setter Property="Foreground" Value="{StaticResource TextBrush}"/>
      <Setter Property="Padding" Value="8,6"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="ListBoxItem">
            <Border x:Name="Bd" Background="Transparent" CornerRadius="7" Margin="0,1">
              <ContentPresenter Margin="{TemplateBinding Padding}"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="#1B222D"/>
              </Trigger>
              <Trigger Property="IsSelected" Value="True">
                <Setter TargetName="Bd" Property="Background" Value="{StaticResource AccentSoftBrush}"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <Style x:Key="Card" TargetType="Border">
      <Setter Property="Background" Value="{StaticResource PanelBrush}"/>
      <Setter Property="BorderBrush" Value="{StaticResource StrokeBrush}"/>
      <Setter Property="BorderThickness" Value="1"/>
      <Setter Property="CornerRadius" Value="12"/>
      <Setter Property="Padding" Value="14,12"/>
      <Setter Property="Margin" Value="0,0,0,10"/>
    </Style>

    <Style x:Key="Caption" TargetType="TextBlock">
      <Setter Property="Foreground" Value="#7A8699"/>
      <Setter Property="FontSize" Value="11"/>
      <Setter Property="FontWeight" Value="SemiBold"/>
      <Setter Property="Margin" Value="2,0,0,8"/>
    </Style>

    <Style x:Key="Label" TargetType="TextBlock">
      <Setter Property="Foreground" Value="{StaticResource MutedBrush}"/>
      <Setter Property="FontSize" Value="12"/>
      <Setter Property="VerticalAlignment" Value="Center"/>
      <Setter Property="Margin" Value="0,0,7,0"/>
    </Style>

    <Style x:Key="Hint" TargetType="TextBlock">
      <Setter Property="Foreground" Value="{StaticResource MutedBrush}"/>
      <Setter Property="FontSize" Value="10.5"/>
      <Setter Property="TextWrapping" Value="Wrap"/>
      <Setter Property="LineHeight" Value="15"/>
    </Style>

    <Style x:Key="InfoValue" TargetType="TextBlock">
      <Setter Property="FontFamily" Value="Consolas"/>
      <Setter Property="FontSize" Value="13.5"/>
      <Setter Property="Foreground" Value="#F2F6FC"/>
      <Setter Property="HorizontalAlignment" Value="Right"/>
      <Setter Property="TextAlignment" Value="Right"/>
      <Setter Property="Margin" Value="0,1.5"/>
    </Style>

    <!-- 信息面板每行左边的说明文字：只交代"这是什么"，不参与读数 -->
    <Style x:Key="InfoLabel" TargetType="TextBlock">
      <Setter Property="FontSize" Value="10.5"/>
      <Setter Property="Foreground" Value="#7E8A9C"/>
      <Setter Property="VerticalAlignment" Value="Center"/>
      <Setter Property="HorizontalAlignment" Value="Left"/>
      <Setter Property="Margin" Value="0,1.5,12,1.5"/>
    </Style>

    <!-- 细滚动条：默认 WPF 亮灰带箭头的那条在深色界面上非常扎眼，这里换成 12px 圆角滑块 -->
    <Style x:Key="SlimScroll" TargetType="ScrollBar">
      <Setter Property="Width" Value="12"/>
      <Setter Property="Background" Value="Transparent"/>
      <Setter Property="Focusable" Value="False"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="ScrollBar">
            <Border Background="Transparent" Padding="3,2">
              <Track x:Name="PART_Track" IsDirectionReversed="True">
                <Track.DecreaseRepeatButton>
                  <RepeatButton Command="ScrollBar.PageUpCommand" Opacity="0" Focusable="False"/>
                </Track.DecreaseRepeatButton>
                <Track.Thumb>
                  <Thumb MinHeight="30">
                    <Thumb.Template>
                      <ControlTemplate TargetType="Thumb">
                        <Border x:Name="Bar" Background="#3C4759" CornerRadius="3"/>
                        <ControlTemplate.Triggers>
                          <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bar" Property="Background" Value="#56657E"/>
                          </Trigger>
                          <Trigger Property="IsDragging" Value="True">
                            <Setter TargetName="Bar" Property="Background" Value="#6D7E99"/>
                          </Trigger>
                        </ControlTemplate.Triggers>
                      </ControlTemplate>
                    </Thumb.Template>
                  </Thumb>
                </Track.Thumb>
                <Track.IncreaseRepeatButton>
                  <RepeatButton Command="ScrollBar.PageDownCommand" Opacity="0" Focusable="False"/>
                </Track.IncreaseRepeatButton>
              </Track>
            </Border>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
      <Style.Triggers>
        <Trigger Property="Orientation" Value="Horizontal">
          <Setter Property="Width" Value="Auto"/>
          <Setter Property="Height" Value="12"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ScrollBar">
                <Border Background="Transparent" Padding="2,3">
                  <Track x:Name="PART_Track">
                    <Track.DecreaseRepeatButton>
                      <RepeatButton Command="ScrollBar.PageLeftCommand" Opacity="0" Focusable="False"/>
                    </Track.DecreaseRepeatButton>
                    <Track.Thumb>
                      <Thumb MinWidth="30">
                        <Thumb.Template>
                          <ControlTemplate TargetType="Thumb">
                            <Border x:Name="Bar" Background="#3C4759" CornerRadius="3"/>
                            <ControlTemplate.Triggers>
                              <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Bar" Property="Background" Value="#56657E"/>
                              </Trigger>
                              <Trigger Property="IsDragging" Value="True">
                                <Setter TargetName="Bar" Property="Background" Value="#6D7E99"/>
                              </Trigger>
                            </ControlTemplate.Triggers>
                          </ControlTemplate>
                        </Thumb.Template>
                      </Thumb>
                    </Track.Thumb>
                    <Track.IncreaseRepeatButton>
                      <RepeatButton Command="ScrollBar.PageRightCommand" Opacity="0" Focusable="False"/>
                    </Track.IncreaseRepeatButton>
                  </Track>
                </Border>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Trigger>
      </Style.Triggers>
    </Style>
  <!-- 窗口控制按钮：无系统标题栏，最小化/最大化/关闭自己画 -->
    <Style x:Key="CaptionButton" TargetType="Button">
      <Setter Property="Width" Value="42"/>
      <Setter Property="Height" Value="30"/>
      <Setter Property="FontFamily" Value="Segoe MDL2 Assets"/>
      <Setter Property="FontSize" Value="10"/>
      <Setter Property="Foreground" Value="#C3CDDE"/>
      <Setter Property="Background" Value="Transparent"/>
      <Setter Property="BorderThickness" Value="0"/>
      <Setter Property="Focusable" Value="False"/>
      <Setter Property="Cursor" Value="Arrow"/>
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="Button">
            <Border x:Name="Bg" Background="{TemplateBinding Background}" CornerRadius="6">
              <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True">
                <Setter TargetName="Bg" Property="Background" Value="#FFFFFF16"/>
                <Setter Property="Foreground" Value="#FFFFFF"/>
              </Trigger>
              <Trigger Property="IsPressed" Value="True">
                <Setter TargetName="Bg" Property="Background" Value="#FFFFFF26"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>

    <Style x:Key="CaptionCloseButton" TargetType="Button" BasedOn="{StaticResource CaptionButton}">
      <Setter Property="Template">
        <Setter.Value>
          <ControlTemplate TargetType="Button">
            <Border x:Name="Bg" Background="{TemplateBinding Background}" CornerRadius="6">
              <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property="IsMouseOver" Value="True">
                <Setter TargetName="Bg" Property="Background" Value="#E81123"/>
                <Setter Property="Foreground" Value="#FFFFFF"/>
              </Trigger>
              <Trigger Property="IsPressed" Value="True">
                <Setter TargetName="Bg" Property="Background" Value="#F1707A"/>
                <Setter Property="Foreground" Value="#FFFFFF"/>
              </Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
  </Grid.Resources>

  <Grid.RowDefinitions>
    <RowDefinition Height="Auto"/>
    <RowDefinition Height="*"/>
    <RowDefinition Height="Auto"/>
  </Grid.RowDefinitions>

  <!-- ═══════════ 顶部工具栏 ═══════════ -->
  <Border Grid.Row="0" x:Name="TopBar" BorderBrush="{StaticResource StrokeBrush}"
          BorderThickness="0,0,0,1" Padding="14,8,8,8">
    <Border.Background>
      <LinearGradientBrush StartPoint="0,0" EndPoint="0,1">
        <GradientStop Color="#151B26" Offset="0"/>
        <GradientStop Color="#111620" Offset="1"/>
      </LinearGradientBrush>
    </Border.Background>
    <Grid>
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="*"/>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="Auto"/>
      </Grid.ColumnDefinitions>

      <StackPanel Grid.Column="0" Orientation="Horizontal" VerticalAlignment="Center" Margin="0,0,14,0">
        <Grid Width="30" Height="30" Margin="0,0,10,0">
          <Border CornerRadius="9">
            <Border.Background>
              <LinearGradientBrush StartPoint="0,0" EndPoint="1,1">
                <GradientStop Color="#5E9BFF" Offset="0"/>
                <GradientStop Color="#2F63C8" Offset="1"/>
              </LinearGradientBrush>
            </Border.Background>
          </Border>
          <Path Data="M11,9 L21,15 L11,21 Z" Fill="White"
                HorizontalAlignment="Center" VerticalAlignment="Center" Opacity="0.95"/>
        </Grid>
        <StackPanel VerticalAlignment="Center">
          <TextBlock Text="LanRemote" Foreground="{StaticResource TextBrush}" FontSize="14.5" FontWeight="SemiBold"/>
          <TextBlock Text="局域网远控 · 控制端" Foreground="#6B768A" FontSize="10" Margin="0,1,0,0"/>
        </StackPanel>
      </StackPanel>

      <!-- 只会显示"连的是哪台、什么状态"，IP / 端口 / 连接码一个字都不露 -->
      <StackPanel Grid.Column="1" Orientation="Horizontal" VerticalAlignment="Center" Margin="2,0,12,0">
        <Border x:Name="TargetPill" CornerRadius="8" Background="#161D29" BorderBrush="#26303F"
                BorderThickness="1" Padding="10,5">
          <StackPanel Orientation="Horizontal">
            <Ellipse x:Name="TargetDot" Width="7" Height="7" Fill="#5A6577" Margin="0,0,8,0"
                     VerticalAlignment="Center"/>
            <TextBlock x:Name="TargetName" Text="还没连过电脑" Foreground="{StaticResource TextBrush}"
                       FontSize="12.5" TextTrimming="CharacterEllipsis" MaxWidth="220" VerticalAlignment="Center"/>
            <TextBlock x:Name="TargetState" Text="" Foreground="#6B768A" FontSize="10.5" Margin="8,0,0,0"
                       VerticalAlignment="Center"/>
          </StackPanel>
        </Border>
      </StackPanel>

      <!-- 高级参数：默认收起，点了顶栏「高级」才出现 -->
      <WrapPanel x:Name="AdvancedBar" Grid.Column="2" Orientation="Horizontal" VerticalAlignment="Center"
                 Visibility="Collapsed">
        <TextBlock Text="地址" Style="{StaticResource Label}"/>
        <TextBox x:Name="HostBox" Text="127.0.0.1" Width="118" Height="32" Style="{StaticResource Input}"
                 Margin="0,0,8,0" ToolTip="被控端 IP，例如 192.168.1.20"/>
        <TextBlock Text="端口" Style="{StaticResource Label}"/>
        <TextBox x:Name="PortBox" Text="8765" Width="58" Height="32" Style="{StaticResource Input}" Margin="0,0,8,0"/>
        <TextBlock Text="连接码" Style="{StaticResource Label}"/>
        <TextBox x:Name="TokenBox" Width="104" Height="32" Style="{StaticResource Input}" Margin="0,0,8,0"
                 ToolTip="被控端一次授权时给你的连接码，填过一次就记住了"/>
      </WrapPanel>

      <StackPanel Grid.Column="3" Orientation="Horizontal" VerticalAlignment="Center">
        <Button x:Name="ConnectButton" Content="连接" Width="78" Height="32" Style="{StaticResource Primary}"
                Margin="0,0,8,0"/>
        <Button x:Name="ControlCenterButton" Content="控制中心" Height="32" Style="{StaticResource Ghost}"
                Margin="0,0,8,0" IsEnabled="False" Visibility="Collapsed"
                ToolTip="会话中的画质、虚拟屏、声音、安全、外设都在这里"/>
        <StackPanel x:Name="MonitorGroup" Orientation="Horizontal" VerticalAlignment="Center"
                    Visibility="Collapsed">
          <TextBlock Text="显示器" Style="{StaticResource Label}"/>
          <ComboBox x:Name="MonitorBox" Width="160" Height="32" Style="{StaticResource Combo}" IsEnabled="False"
                    Margin="0,0,8,0"/>
        </StackPanel>
        <Button x:Name="AdvancedButton" Content="高级" Width="60" Height="32" Style="{StaticResource Ghost}"
                Margin="0,0,6,0" ToolTip="显示地址 / 端口 / 连接码 / 帧率（平时收起来，免得被人看到）"/>
        <Border Width="1" Height="20" Background="{StaticResource StrokeBrush}" Margin="0,0,10,0"/>
        <Button x:Name="DevicesButton" Content="设备" Width="56" Height="32" Style="{StaticResource Ghost}"
                Margin="0,0,6,0" ToolTip="回到设备列表（在线电脑 / 上次连接）"/>
        <Button x:Name="FullscreenButton" Content="全屏 F11" Height="32" Style="{StaticResource Ghost}" Margin="0,0,6,0"/>
        <Button x:Name="SidebarButton" Content="面板" Width="54" Height="32" Style="{StaticResource Ghost}"/>
      </StackPanel>

      <StackPanel Grid.Column="4" Orientation="Horizontal" VerticalAlignment="Center" Margin="8,0,0,0"
                  TextOptions.TextRenderingMode="Grayscale">
        <Button x:Name="MinButton" Content="&#xE921;" Style="{StaticResource CaptionButton}"
                ToolTip="最小化"/>
        <Button x:Name="MaxButton" Content="&#xE922;" Style="{StaticResource CaptionButton}"
                ToolTip="最大化 / 还原（双击顶栏也可以）"/>
        <Button x:Name="CloseButton" Content="&#xE8BB;" Style="{StaticResource CaptionCloseButton}"
                ToolTip="关闭"/>
      </StackPanel>
    </Grid>
  </Border>

  <!-- ═══════════ 主区域 ═══════════ -->
  <Grid Grid.Row="1">
    <Grid.ColumnDefinitions>
      <ColumnDefinition Width="*"/>
      <ColumnDefinition Width="Auto"/>
    </Grid.ColumnDefinitions>

    <Border Grid.Column="0" x:Name="StageBorder" Margin="12" Background="#05070A"
            BorderBrush="{StaticResource StrokeBrush}" BorderThickness="1" CornerRadius="10"
            ClipToBounds="True">
      <Grid x:Name="Stage" Background="Transparent" Focusable="True">
        <!-- 1:1 像素对齐（2026-12-18）：解码面尺寸已经等于屏幕上真实占的像素，这里必须
             Stretch=None + NearestNeighbor 做逐像素贴图。以前用 Stretch=Uniform + HighQuality，
             每帧都要把整幅画面重采样一次（1447 → 1448.4 这种非整数比例），代价是文字发虚、
             细线变灰、GPU 白烧一遍滤波。宽高与居中偏移由 MainWindow.ApplyImageGeometry 按
             RenderSizePolicy.FitDisplay 的整数物理像素结果写入。 -->
        <Image x:Name="ScreenImage" Stretch="None" HorizontalAlignment="Left" VerticalAlignment="Top"
               RenderOptions.BitmapScalingMode="NearestNeighbor"/>
        <!-- 自动重连浮层：重连期间保留最后一帧，只在画面中央提示进度，不把画面擦掉 -->
        <Border x:Name="ReconnectOverlay" HorizontalAlignment="Center" VerticalAlignment="Center"
                Background="#D9000000" BorderBrush="#33FFFFFF" BorderThickness="1" CornerRadius="14"
                Padding="22,14" Visibility="Collapsed" IsHitTestVisible="False">
          <StackPanel HorizontalAlignment="Center">
            <TextBlock x:Name="ReconnectText" Foreground="#F2F5F9" FontSize="15" FontWeight="Medium"
                       HorizontalAlignment="Center"/>
            <TextBlock Text="正在尝试自动重连，画面会保留到恢复时" Foreground="#9AA5B5" FontSize="11.5"
                       HorizontalAlignment="Center" Margin="0,6,0,0"/>
          </StackPanel>
        </Border>
        <!-- 自绘远端光标：被控端不再把系统光标编进画面（draw_mouse=0），
             改由这里按输入事件即时画出。否则光标只能跟着视频帧 60 次/秒跳，
             快速甩动时看起来就是一个个"瞬移"的点，看不到轨迹。 -->
        <Path x:Name="RemoteCursor" Visibility="Collapsed" IsHitTestVisible="False"
              HorizontalAlignment="Left" VerticalAlignment="Top"
              Fill="White" Stroke="#101820" StrokeThickness="1.2"
              Data="M 0,0 L 0,17 L 4.3,13 L 7.2,19.4 L 10,18.2 L 7.1,11.9 L 12.6,11.6 Z">
          <Path.RenderTransform>
            <TranslateTransform x:Name="RemoteCursorShift"/>
          </Path.RenderTransform>
        </Path>
        <StackPanel x:Name="Placeholder" HorizontalAlignment="Center" VerticalAlignment="Center"
                    IsHitTestVisible="False" MaxWidth="430">
          <!-- 未连接时的空状态：一个屏幕图标 + 一句人话，不摆任何技术字段 -->
          <Border Width="76" Height="76" CornerRadius="22" HorizontalAlignment="Center" Background="#0E141D"
                  BorderBrush="#1E2836" BorderThickness="1">
            <Grid Width="38" Height="30" HorizontalAlignment="Center" VerticalAlignment="Center">
              <Border Width="38" Height="24" CornerRadius="4" BorderBrush="#4E5A6D" BorderThickness="2"
                      VerticalAlignment="Top"/>
              <Border Width="14" Height="2" CornerRadius="1" Background="#3C4657" VerticalAlignment="Bottom"
                      Margin="0,0,0,1"/>
            </Grid>
          </Border>
          <TextBlock Text="还没连上电脑" HorizontalAlignment="Center" Foreground="#7C8798" FontSize="19"
                     FontWeight="Medium" Margin="0,18,0,0"/>
          <TextBlock Text="左边挑一台在线电脑，双击就进去；也可以用对方给你的连接码直连"
                     HorizontalAlignment="Center" TextAlignment="Center" TextWrapping="Wrap"
                     Foreground="#4A5464" FontSize="12.5" Margin="0,9,0,0" LineHeight="21"/>
          <TextBlock x:Name="PlaceholderHint" Text="连接码只用一次，连过的电脑会记住，下次不用再填"
                     HorizontalAlignment="Center" TextAlignment="Center" TextWrapping="Wrap"
                     Foreground="#333C4A" FontSize="11.5" Margin="0,14,0,0"/>
        </StackPanel>
        <Border x:Name="Toast" HorizontalAlignment="Center" VerticalAlignment="Bottom" Margin="0,0,0,18"
                Background="#F210151D" BorderBrush="#2C3543" BorderThickness="1"
                CornerRadius="10" Padding="16,9" Visibility="Collapsed">
          <TextBlock x:Name="ToastText" Foreground="{StaticResource TextBrush}" FontSize="12"/>
        </Border>

        <!-- Moonlight 风格信息面板：叠在画面上，默认贴左上角，位置/透明度可在侧栏改 -->
        <Border x:Name="InfoOverlay" HorizontalAlignment="Left" VerticalAlignment="Top" Margin="22,22,0,0"
                Background="#EB000000" BorderBrush="#33FFFFFF" BorderThickness="1" CornerRadius="14"
                Padding="18,14" IsHitTestVisible="False" Visibility="Collapsed">
          <!-- 每行"标签 + 值"：贴左边时整体靠左，贴右边时整体靠右，值始终贴住所在边 -->
          <Grid x:Name="InfoGrid" HorizontalAlignment="Left">
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width="Auto"/>
              <ColumnDefinition Width="Auto" MinWidth="76"/>
            </Grid.ColumnDefinitions>
            <Grid.RowDefinitions>
              <RowDefinition Height="Auto"/>
              <RowDefinition Height="Auto"/>
              <RowDefinition Height="Auto"/>
              <RowDefinition Height="Auto"/>
              <RowDefinition Height="Auto"/>
              <RowDefinition Height="Auto"/>
              <RowDefinition Height="Auto"/>
              <RowDefinition Height="Auto"/>
              <RowDefinition Height="Auto"/>
              <RowDefinition Height="Auto"/>
            </Grid.RowDefinitions>

            <TextBlock Grid.Row="0" Grid.Column="0" Text="时长" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="0" Grid.Column="1" x:Name="OvTime" Text="00:00:00" Style="{StaticResource InfoValue}"/>

            <TextBlock Grid.Row="1" Grid.Column="0" Text="传输" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="1" Grid.Column="1" x:Name="OvTransport" Text="TCP LAN" Style="{StaticResource InfoValue}"/>

            <TextBlock Grid.Row="2" Grid.Column="0" Text="帧率" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="2" Grid.Column="1" x:Name="OvFps" Text="0 fps" Style="{StaticResource InfoValue}"/>

            <TextBlock Grid.Row="3" Grid.Column="0" Text="码率" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="3" Grid.Column="1" x:Name="OvBitrate" Text="0 Kbps" Style="{StaticResource InfoValue}"/>

            <TextBlock Grid.Row="4" Grid.Column="0" Text="延迟" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="4" Grid.Column="1" x:Name="OvLatency" Text="— ms" Style="{StaticResource InfoValue}"/>

            <TextBlock Grid.Row="5" Grid.Column="0" Text="帧耗时" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="5" Grid.Column="1" x:Name="OvFrame" Text="— ms" Style="{StaticResource InfoValue}"/>

            <TextBlock Grid.Row="6" Grid.Column="0" Text="丢包" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="6" Grid.Column="1" x:Name="OvLoss" Text="0.0%" Style="{StaticResource InfoValue}"/>

            <TextBlock Grid.Row="7" Grid.Column="0" Text="分辨率" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="7" Grid.Column="1" x:Name="OvResolution" Text="—" Style="{StaticResource InfoValue}"/>

            <!-- 当前画质 + 分辨率下的网络消耗，一分钟大约吃掉多少流量 -->
            <TextBlock Grid.Row="8" Grid.Column="0" Text="流量" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="8" Grid.Column="1" x:Name="OvTraffic" Text="— MB/分" Style="{StaticResource InfoValue}"/>

            <!-- 真 e2e：采集→上屏；无样本显示 —，不显示 0 -->
            <TextBlock Grid.Row="9" Grid.Column="0" Text="端到端" Style="{StaticResource InfoLabel}"/>
            <TextBlock Grid.Row="9" Grid.Column="1" x:Name="OvE2e" Text="—" Style="{StaticResource InfoValue}"/>
          </Grid>
        </Border>
      </Grid>
    </Border>

    <Border Grid.Column="1" x:Name="Sidebar" Width="336" Background="{StaticResource PanelBrush}"
            BorderBrush="{StaticResource StrokeBrush}" BorderThickness="1,0,0,0">
      <Grid>
        <Grid.RowDefinitions>
          <RowDefinition Height="Auto"/>
          <RowDefinition Height="*"/>
        </Grid.RowDefinitions>

        <Border Grid.Row="0" Background="#0D121A" BorderBrush="{StaticResource HairBrush}" BorderThickness="0,0,0,1"
                Padding="6,6">
          <UniformGrid Columns="2">
            <ToggleButton x:Name="TabControl" Content="控制台" Style="{StaticResource Segment}" IsChecked="True"/>
            <ToggleButton x:Name="TabTransfer" Content="文件传输" Style="{StaticResource Segment}"/>
          </UniformGrid>
        </Border>

        <!-- 文件传输 -->
        <Grid Grid.Row="1" x:Name="TransferPanel" Margin="10" Visibility="Collapsed">
          <Grid.RowDefinitions>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="*"/>
            <RowDefinition Height="Auto"/>
            <RowDefinition Height="150"/>
          </Grid.RowDefinitions>

          <Grid Grid.Row="0" Margin="0,0,0,8">
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width="*"/>
              <ColumnDefinition Width="Auto"/>
              <ColumnDefinition Width="Auto"/>
            </Grid.ColumnDefinitions>
            <Grid Grid.Column="0">
              <TextBox x:Name="PathBox" Height="32" Style="{StaticResource Input}"
                       ToolTip="被控端路径，留空查看盘符"/>
              <TextBlock x:Name="PathHint" Text="远程路径（留空看盘符）" Foreground="#525C6B" FontSize="12"
                         Margin="12,0,0,0" VerticalAlignment="Center" IsHitTestVisible="False"/>
            </Grid>
            <Button x:Name="UpButton" Grid.Column="1" Content="上级" Height="32" Style="{StaticResource Ghost}" Margin="6,0,0,0"/>
            <Button x:Name="RefreshButton" Grid.Column="2" Content="刷新" Height="32" Style="{StaticResource Ghost}" Margin="6,0,0,0"/>
          </Grid>

          <StackPanel Grid.Row="1" Orientation="Horizontal" Margin="0,0,0,6">
            <Button x:Name="UploadButton" Content="上传文件" Height="30" Style="{StaticResource Ghost}" Margin="0,0,6,0"/>
            <Button x:Name="DownloadButton" Content="下载所选" Height="30" Style="{StaticResource Ghost}" Margin="0,0,6,0"/>
            <Button x:Name="DiagTargetButton" Content="启动判层靶子" Height="30" Style="{StaticResource Ghost}"
                    ToolTip="先把 RawInputTarget.exe 上传到接收目录，再启动它做输入判层；采样日志在接收目录 RawInputTarget-run.log"/>
          </StackPanel>

          <Border Grid.Row="2" Background="#0E141C" CornerRadius="10" BorderBrush="{StaticResource StrokeBrush}"
                  BorderThickness="1" Margin="0,0,0,8">
            <Grid>
              <Grid.RowDefinitions>
                <RowDefinition Height="Auto"/>
                <RowDefinition Height="*"/>
              </Grid.RowDefinitions>
              <StackPanel Orientation="Horizontal" Margin="10,8,0,6">
                <Border Width="3" Height="10" CornerRadius="2" Background="{StaticResource AccentBrush}"
                        Margin="0,0,6,0" VerticalAlignment="Center" Opacity="0.85"/>
                <TextBlock Text="远程目录" Foreground="#95A2B6" FontSize="10.5" FontWeight="SemiBold"/>
              </StackPanel>
              <ListBox x:Name="FileList" Grid.Row="1" Background="Transparent" BorderThickness="0" Margin="4,0,4,6"
                       ItemContainerStyle="{StaticResource ListItem}" ScrollViewer.HorizontalScrollBarVisibility="Disabled"/>
            </Grid>
          </Border>

          <TextBlock x:Name="TransferHint" Grid.Row="3" Text="双击目录进入，双击文件下载"
                     Foreground="{StaticResource MutedBrush}" FontSize="11" Margin="2,0,0,6"/>

          <Border Grid.Row="4" Background="#0E141C" CornerRadius="10" BorderBrush="{StaticResource StrokeBrush}"
                  BorderThickness="1">
            <Grid>
              <Grid.RowDefinitions>
                <RowDefinition Height="Auto"/>
                <RowDefinition Height="*"/>
              </Grid.RowDefinitions>
              <StackPanel Orientation="Horizontal" Margin="10,8,0,6">
                <Border Width="3" Height="10" CornerRadius="2" Background="{StaticResource AccentBrush}"
                        Margin="0,0,6,0" VerticalAlignment="Center" Opacity="0.85"/>
                <TextBlock Text="传输队列" Foreground="#95A2B6" FontSize="10.5" FontWeight="SemiBold"/>
              </StackPanel>
              <ListBox x:Name="TransferList" Grid.Row="1" Background="Transparent" BorderThickness="0" Margin="4,0,4,6"
                       ItemContainerStyle="{StaticResource ListItem}" ScrollViewer.HorizontalScrollBarVisibility="Disabled"/>
            </Grid>
          </Border>
        </Grid>

        <!-- 控制台 -->
        <ScrollViewer Grid.Row="1" x:Name="ControlPanel" VerticalScrollBarVisibility="Auto" Margin="10">
          <StackPanel>
            <Border Style="{StaticResource Card}">
              <StackPanel>
                <StackPanel Orientation="Horizontal" Margin="2,0,0,9">
                  <Border Width="3" Height="11" CornerRadius="2" Background="{StaticResource AccentBrush}"
                          Margin="0,0,7,0" VerticalAlignment="Center" Opacity="0.85"/>
                  <TextBlock Text="画面信息" Foreground="#95A2B6" FontSize="11" FontWeight="SemiBold"/>
                </StackPanel>
                <Grid x:Name="InfoRow" Background="Transparent" Cursor="Hand" Margin="0,0,0,2">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <StackPanel Grid.Column="0">
                    <TextBlock Text="显示信息面板" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                    <TextBlock Text="在画面上叠加时长 / 帧率 / 码率 / 延迟" Foreground="{StaticResource MutedBrush}"
                               FontSize="10" Margin="0,2,0,0"/>
                  </StackPanel>
                  <ToggleButton Grid.Column="1" x:Name="InfoSwitch" Style="{StaticResource Switch}"
                                IsChecked="True" VerticalAlignment="Center"/>
                </Grid>

                <!-- 位置：四角贴边，左右各吸各的边 -->
                <TextBlock x:Name="InfoPosLabel" Text="面板位置" Foreground="{StaticResource MutedBrush}"
                           FontSize="10" Margin="2,8,0,4"/>
                <UniformGrid x:Name="InfoPosGrid" Columns="4">
                  <ToggleButton x:Name="OvPosLT" Content="左上" Style="{StaticResource MiniSegment}"/>
                  <ToggleButton x:Name="OvPosRT" Content="右上" Style="{StaticResource MiniSegment}"/>
                  <ToggleButton x:Name="OvPosLB" Content="左下" Style="{StaticResource MiniSegment}"/>
                  <ToggleButton x:Name="OvPosRB" Content="右下" Style="{StaticResource MiniSegment}"/>
                </UniformGrid>

                <!-- 透明度 -->
                <Grid Margin="2,8,2,0">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="Auto"/>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="34"/>
                  </Grid.ColumnDefinitions>
                  <TextBlock x:Name="InfoOpacityLabel" Text="透明度" Foreground="{StaticResource MutedBrush}"
                             FontSize="10" VerticalAlignment="Center"/>
                  <Slider Grid.Column="1" x:Name="InfoOpacitySlider" Style="{StaticResource SlimSlider}"
                          Minimum="35" Maximum="100" Value="92" Margin="10,0,8,0" VerticalAlignment="Center"/>
                  <TextBlock Grid.Column="2" x:Name="InfoOpacityText" Text="92%" Foreground="#95A2B6"
                             FontSize="10.5" VerticalAlignment="Center" TextAlignment="Right"/>
                </Grid>
              </StackPanel>
            </Border>

            <Border Style="{StaticResource Card}">
              <StackPanel>
                <StackPanel Orientation="Horizontal" Margin="2,0,0,9">
                  <Border Width="3" Height="11" CornerRadius="2" Background="{StaticResource AccentBrush}"
                          Margin="0,0,7,0" VerticalAlignment="Center" Opacity="0.85"/>
                  <TextBlock Text="画质" Foreground="#95A2B6" FontSize="11" FontWeight="SemiBold"/>
                </StackPanel>
                <!-- 关闭屏幕（对标 UU 的"关闭显示屏"，这里改叫"关闭屏幕"更贴实际）：
                     走的是超级屏——桌面整体搬到虚拟显示器，物理输出从拓扑里摘掉，
                     物理屏真的无信号，而抓到的是虚拟屏的合成结果，帧率不受影响。 -->
                <Grid x:Name="DisplayOffRow" Background="Transparent" Cursor="Hand" Margin="0,0,0,8">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <StackPanel Grid.Column="0" Margin="0,0,12,0">
                    <TextBlock Text="关闭屏幕" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                    <TextBlock Text="桌面搬到超级屏，物理屏真的无信号，远控画面照常流畅；关掉即恢复" Foreground="{StaticResource CaptionBrush}"
                               FontSize="10.5" TextWrapping="Wrap"/>
                  </StackPanel>
                  <ToggleButton Grid.Column="1" x:Name="DisplayOffSwitch" Style="{StaticResource Switch}" VerticalAlignment="Center"/>
                </Grid>
                <!-- ── 分辨率（改的是超级屏的模式，不动物理屏） ── -->
                <TextBlock Text="分辨率" Foreground="{StaticResource CaptionBrush}" FontSize="10.5" Margin="2,2,0,5"/>
                <ComboBox x:Name="OutputModeBox" Style="{StaticResource Combo}"/>
                <TextBlock Text="调整分辨率会使用超级屏（虚拟显示器）：物理屏断信号，退出时自动还原；「跟随当前显示屏」按本机屏尺寸建超级屏（可大于被控端原生），驱动没有该档位时自动降级并写明原因"
                           Foreground="{StaticResource CaptionBrush}" FontSize="10.5" TextWrapping="Wrap"
                           Margin="2,6,0,0"/>
                <ComboBox x:Name="CustomResBox" Style="{StaticResource Combo}" Visibility="Collapsed"
                          Margin="0,6,0,0"/>
                <TextBlock x:Name="OutputModeText" Text="跟随被控端（原始分辨率）"
                           Foreground="{StaticResource CaptionBrush}" FontSize="10.5" TextWrapping="Wrap"
                           Margin="2,6,0,10"/>
                <!-- 缩放 = 被控端 Windows 自己的「缩放与布局」：界面真的变大，分辨率不动、比例不动 -->
                <TextBlock Text="缩放：改被控端 Windows 的文本与应用大小（同设置里的 125%），不改分辨率也不改比例；选完 1~2 秒任务栏就会跟着变，已开着的程序重开窗口后跟随"
                           Foreground="{StaticResource CaptionBrush}" FontSize="10.5" TextWrapping="Wrap"
                           Margin="2,-6,0,6"/>
                <Grid Margin="0,0,0,10">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="Auto"/>
                    <ColumnDefinition Width="*"/>
                  </Grid.ColumnDefinitions>
                  <TextBlock Grid.Column="0" Text="缩放" Foreground="{StaticResource CaptionBrush}" FontSize="11"
                             VerticalAlignment="Center" Margin="2,0,10,0"/>
                  <ComboBox Grid.Column="1" x:Name="ScaleBox" Style="{StaticResource Combo}"/>
                </Grid>
                <!-- 真彩 4:4:4：色度不抽样，文字与彩色细边不糊；代价是码率约翻倍 -->
                <Grid x:Name="TrueColorRow" Background="Transparent" Cursor="Hand" Margin="0,8,0,0">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <StackPanel Grid.Column="0" Margin="0,0,12,0">
                    <TextBlock Text="真彩 4:4:4" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                    <TextBlock Text="文字与细边不糊，码率约翻倍" Foreground="{StaticResource CaptionBrush}"
                               FontSize="10.5" TextWrapping="Wrap"/>
                  </StackPanel>
                  <ToggleButton Grid.Column="1" x:Name="TrueColorSwitch" Style="{StaticResource Switch}" VerticalAlignment="Center"/>
                </Grid>
                <!-- 自适应画质：原来单独一张卡片，和真彩本来就是同一件事，合成一块 -->
                <Grid x:Name="AutoQualityRow" Background="Transparent" Cursor="Hand" Margin="0,8,0,2">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <StackPanel Grid.Column="0" Margin="0,0,10,0">
                    <TextBlock Text="自适应画质" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                    <TextBlock Text="按 RTT 自动升降帧率与码率" Foreground="{StaticResource CaptionBrush}"
                               FontSize="10.5" TextWrapping="Wrap"/>
                  </StackPanel>
                  <ToggleButton Grid.Column="1" x:Name="AutoQualitySwitch" Style="{StaticResource Switch}"
                                IsChecked="True" VerticalAlignment="Center" Margin="0,0,0,6"/>
                </Grid>
                <TextBlock x:Name="QualityText" Text="—" Foreground="{StaticResource MutedBrush}" FontSize="11"
                           Margin="2,2,0,0"/>

                <!-- ── 帧率 ──
                     画质那几项（真彩/自适应/分辨率）已经在上面一块里，这里只留帧率与网络占用。 -->
                <Border Height="1" Background="{StaticResource HairBrush}" Margin="0,10,0,10"/>

                <TextBlock Text="帧率" Foreground="{StaticResource CaptionBrush}" FontSize="10.5" Margin="2,0,0,5"/>
                <ComboBox x:Name="FpsBox" Style="{StaticResource Combo}"/>

                <!-- 帧率上限的实话必须写在选项旁边：被控端那块屏只有 60Hz 时，
                     选 120 会被压回 60，下拉框自己跳回去而不解释，就是"切了没反应"。 -->
                <TextBlock x:Name="FpsHint" Text="上限取决于被控端屏幕刷新率" Foreground="{StaticResource CaptionBrush}"
                           FontSize="10.5" TextWrapping="Wrap" Margin="2,4,0,0"/>

                <!-- ── 网络占用 ──
                     局域网里跑远控的人也会关心"这画质一分钟吃多少"，尤其是手机热点/异地走公网的时候。
                     数字取实测下行码率（不是估算），所以静止桌面会看到它自己变小。 -->
                <Border Height="1" Background="{StaticResource HairBrush}" Margin="0,12,0,10"/>
                <Grid>
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <TextBlock Grid.Column="0" Text="网络占用" Foreground="{StaticResource TextBrush}" FontSize="13"
                             VerticalAlignment="Center"/>
                  <TextBlock Grid.Column="1" x:Name="TrafficText" Text="—" Foreground="#7FB0FF"
                             FontSize="13" FontWeight="SemiBold" VerticalAlignment="Center"/>
                </Grid>
                <TextBlock x:Name="TrafficHint" Text="按当前画质与分辨率实测：一分钟大约吃掉多少流量"
                           Foreground="{StaticResource CaptionBrush}" FontSize="10.5" TextWrapping="Wrap"
                           Margin="0,3,0,0"/>

                <ComboBox x:Name="OutputBox" Style="{StaticResource Combo}" Visibility="Collapsed"/>
              </StackPanel>
            </Border>

            <Border Style="{StaticResource Card}">
              <StackPanel>
                <StackPanel Orientation="Horizontal" Margin="2,0,0,9">
                  <Border Width="3" Height="11" CornerRadius="2" Background="{StaticResource AccentBrush}"
                          Margin="0,0,7,0" VerticalAlignment="Center" Opacity="0.85"/>
                  <TextBlock Text="音频与输入" Foreground="#95A2B6" FontSize="11" FontWeight="SemiBold"/>
                </StackPanel>
                <Grid x:Name="MuteRow" Background="Transparent" Cursor="Hand" Margin="0,2,0,6">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <StackPanel Grid.Column="0" Margin="0,0,12,0">
                    <TextBlock Text="静音被控端" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                    <TextBlock Text="只关被控端扬声器，这边照常听" Foreground="{StaticResource CaptionBrush}"
                               FontSize="10.5" TextWrapping="Wrap"/>
                  </StackPanel>
                  <ToggleButton Grid.Column="1" x:Name="MuteSwitch" Style="{StaticResource Switch}"/>
                </Grid>

                <!-- 虚拟音量：只缩放"这边听到的"被控端声音，不碰被控端系统音量。
                     好处是调大小声不会把被控端弄出声，也不会解除它的静音。 -->
                <Grid Margin="2,2,2,4">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <StackPanel Grid.Column="0" Margin="0,0,10,0">
                    <TextBlock Text="虚拟音量" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                    <TextBlock Text="只改这边听到的大小，不动被控端音量" Foreground="{StaticResource CaptionBrush}"
                               FontSize="10.5" TextWrapping="Wrap"/>
                  </StackPanel>
                  <TextBlock Grid.Column="1" x:Name="AudioVolumeText" Text="100%" Foreground="#95A2B6"
                             FontSize="12" FontWeight="SemiBold" VerticalAlignment="Top" Margin="0,2,0,0"/>
                </Grid>
                <Slider x:Name="AudioVolumeSlider" Style="{StaticResource SlimSlider}"
                        Minimum="0" Maximum="200" Value="100" Margin="2,0,2,8"/>
                <Grid x:Name="RelativeRow" Background="Transparent" Cursor="Hand" Margin="0,2,0,6">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <StackPanel Grid.Column="0" Margin="0,0,12,0">
                    <TextBlock Text="相对鼠标" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                    <TextBlock x:Name="RelativeHintText" Text="锁定光标，适合 3D 游戏视角" Foreground="{StaticResource CaptionBrush}"
                               FontSize="10.5" TextWrapping="Wrap"/>
                  </StackPanel>
                  <ToggleButton Grid.Column="1" x:Name="RelativeSwitch" Style="{StaticResource Switch}"/>
                </Grid>
                <TextBlock x:Name="GamepadText" Text="手柄：未检测到" Foreground="{StaticResource MutedBrush}"
                           FontSize="11" Margin="0,2,0,0"/>
              </StackPanel>
            </Border>

            <!-- 远控控制：原来弹出式"控制中心"的内容，全部搬到控制台里 -->
            <Border x:Name="RemoteControlCard" Style="{StaticResource Card}">
              <StackPanel>
                <StackPanel Orientation="Horizontal" Margin="2,0,0,9">
                  <Border Width="3" Height="11" CornerRadius="2" Background="{StaticResource AccentBrush}"
                          Margin="0,0,7,0" VerticalAlignment="Center" Opacity="0.85"/>
                  <TextBlock Text="远控控制" Foreground="#95A2B6" FontSize="11" FontWeight="SemiBold"/>
                </StackPanel>

                <!-- 分辨率 / 缩放 / 帧率 已经搬到「画质」卡：它们是同一栏参数，这里不再重复一份 -->
                <Grid x:Name="LockOnExitRow" Background="Transparent" Cursor="Hand" Margin="0,0,0,6">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <StackPanel Grid.Column="0" Margin="0,0,12,0">
                    <TextBlock Text="结束后锁定被控端" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                    <TextBlock Text="断开时立刻锁上远端 Windows，人走屏黑" Foreground="{StaticResource CaptionBrush}"
                               FontSize="10.5" TextWrapping="Wrap"/>
                  </StackPanel>
                  <ToggleButton Grid.Column="1" x:Name="LockOnExitSwitch" Style="{StaticResource Switch}"
                                VerticalAlignment="Center"/>
                </Grid>

                <Button x:Name="LockNowButton" Content="立即锁定被控端" Height="32" Style="{StaticResource Ghost}"
                        HorizontalAlignment="Stretch" Margin="0,2,0,6"/>
                <!-- 关屏已在上面「画质 › 关闭屏幕」里，这里不再重复放一遍 -->
                <Button x:Name="ConfigFolderButton" Content="打开配置目录" Height="32" Style="{StaticResource Ghost}"
                        HorizontalAlignment="Stretch" Margin="0,0,0,2"/>
                <Button x:Name="ExportDiagButton" Content="导出诊断包" Height="32" Style="{StaticResource Ghost}"
                        HorizontalAlignment="Stretch" Margin="0,0,0,2"/>
                <!-- 「更新被控端…」已删：版本闸门接管了更新（连上就核对版本、点一次确认后全自动），
                     留着是会和新链路打架的旧入口 -->
              </StackPanel>
            </Border>

            <Border Style="{StaticResource Card}">
              <StackPanel>
                <StackPanel Orientation="Horizontal" Margin="2,0,0,9">
                  <Border Width="3" Height="11" CornerRadius="2" Background="{StaticResource AccentBrush}"
                          Margin="0,0,7,0" VerticalAlignment="Center" Opacity="0.85"/>
                  <TextBlock Text="安全 / 防锁死" Foreground="#95A2B6" FontSize="11" FontWeight="SemiBold"/>
                </StackPanel>
                <Grid x:Name="PanicRow" Background="Transparent" Cursor="Hand" Margin="0,2,0,6">
                  <Grid.ColumnDefinitions>
                    <ColumnDefinition Width="*"/>
                    <ColumnDefinition Width="Auto"/>
                  </Grid.ColumnDefinitions>
                  <StackPanel Grid.Column="0">
                    <TextBlock Text="安全快捷键" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                    <TextBlock Text="按一下把鼠标还给本机并切出去，再按一下重新锁进远控" Foreground="{StaticResource MutedBrush}"
                               FontSize="10" TextWrapping="Wrap"/>
                  </StackPanel>
                  <ToggleButton Grid.Column="1" x:Name="PanicSwitch" Style="{StaticResource Switch}" IsChecked="True"/>
                </Grid>
                <ComboBox x:Name="PanicKeyBox" Style="{StaticResource Combo}" Margin="0,0,0,6"/>
                <Button x:Name="ReleaseButton" Content="立即释放输入" Height="30" Style="{StaticResource Ghost}"
                        HorizontalAlignment="Stretch" Margin="0,0,0,6"/>
                <TextBlock x:Name="PanicHint" Text="远控输入：已经接管" Foreground="{StaticResource MutedBrush}"
                           FontSize="11" TextWrapping="Wrap"/>
              </StackPanel>
            </Border>

            <Border Style="{StaticResource Card}">
              <StackPanel>
                <StackPanel Orientation="Horizontal" Margin="2,0,0,9">
                  <Border Width="3" Height="11" CornerRadius="2" Background="{StaticResource AccentBrush}"
                          Margin="0,0,7,0" VerticalAlignment="Center" Opacity="0.85"/>
                  <TextBlock Text="应急" Foreground="#95A2B6" FontSize="11" FontWeight="SemiBold"/>
                </StackPanel>
                <Button x:Name="LockButton" Content="锁定远端 Windows" Height="30" Style="{StaticResource Ghost}"
                        HorizontalAlignment="Stretch" Margin="0,0,0,6"/>
                <Button x:Name="RebuildButton" Content="重建视频管线" Height="30" Style="{StaticResource Ghost}"
                        HorizontalAlignment="Stretch" Margin="0,0,0,6"/>
                <Button x:Name="QuitAgentButton" Content="结束被控端程序" Height="30" Style="{StaticResource Danger}"
                        HorizontalAlignment="Stretch"/>
                <TextBlock Text="结束被控端会关闭远端程序，但不会关机" Foreground="{StaticResource MutedBrush}"
                           FontSize="10" Margin="0,6,0,0" TextWrapping="Wrap"/>
              </StackPanel>
            </Border>
          </StackPanel>
        </ScrollViewer>
      </Grid>
    </Border>
  </Grid>

  <!-- ═══════════ 连接首页：在线电脑 / 上次连接 / 连接串 ═══════════ -->
  <Grid x:Name="HomePanel" Grid.Row="1" Grid.ColumnSpan="2" Background="{StaticResource BgBrush}"
        Panel.ZIndex="20">
    <Grid Margin="20,16">
      <Grid.RowDefinitions>
        <RowDefinition Height="Auto"/>
        <RowDefinition Height="*"/>
      </Grid.RowDefinitions>

      <!-- 首屏问候条：给不熟这套东西的人一句话说明"现在该干什么" -->
      <Border Grid.Row="0" CornerRadius="14" Padding="22,18" BorderThickness="1" BorderBrush="#1E2A3C">
        <Border.Background>
          <LinearGradientBrush StartPoint="0,0" EndPoint="1,1">
            <GradientStop Color="#16233A" Offset="0"/>
            <GradientStop Color="#101722" Offset="0.55"/>
            <GradientStop Color="#0E141D" Offset="1"/>
          </LinearGradientBrush>
        </Border.Background>
        <Grid>
          <Grid.ColumnDefinitions>
            <ColumnDefinition Width="*"/>
            <ColumnDefinition Width="Auto"/>
          </Grid.ColumnDefinitions>
          <StackPanel Grid.Column="0" VerticalAlignment="Center">
            <TextBlock Text="连接你的电脑" Foreground="#EAF0F8" FontSize="24" FontWeight="SemiBold"/>
            <TextBlock Text="和你在同一个 Wi-Fi 里的电脑会自动出现在下面，双击就进去，不用记 IP。"
                       Foreground="#8C99AC" FontSize="12.5" Margin="0,8,0,0" TextWrapping="Wrap"/>
          </StackPanel>
          <StackPanel Grid.Column="1" Orientation="Horizontal" VerticalAlignment="Center" Margin="18,0,0,0">
            <Border CornerRadius="9" Background="#12202F" BorderBrush="#25303F" BorderThickness="1"
                    Padding="12,8" Margin="0,0,8,0">
              <StackPanel>
                <TextBlock Text="已配对" Foreground="#6B768A" FontSize="10"/>
                <TextBlock x:Name="HeroPairedText" Text="0 台" Foreground="#CFE0F7" FontSize="15"
                           FontWeight="SemiBold" Margin="0,2,0,0"/>
              </StackPanel>
            </Border>
            <Border CornerRadius="9" Background="#101B28" Padding="12,8">
              <StackPanel>
                <TextBlock Text="在线" Foreground="#6B768A" FontSize="10"/>
                <TextBlock x:Name="HeroOnlineText" Text="0 台" Foreground="#9FE7C8" FontSize="15"
                           FontWeight="SemiBold" Margin="0,2,0,0"/>
              </StackPanel>
            </Border>
          </StackPanel>
        </Grid>
      </Border>

      <Grid Grid.Row="1" Margin="0,14,0,0">
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width="*"/>
          <ColumnDefinition Width="360"/>
        </Grid.ColumnDefinitions>

      <!-- 左：在线电脑 -->
      <Grid Grid.Column="0" Margin="0,0,18,0">
        <Grid.RowDefinitions>
          <RowDefinition Height="Auto"/>
          <RowDefinition Height="Auto"/>
          <RowDefinition Height="*"/>
          <RowDefinition Height="Auto"/>
        </Grid.RowDefinitions>

        <StackPanel Grid.Row="0" Orientation="Horizontal" Margin="0,0,0,10">
          <TextBlock Text="同一网络里的电脑" Foreground="{StaticResource TextBrush}" FontSize="17" FontWeight="SemiBold"/>
          <TextBlock x:Name="DiscoverText" Text="正在搜索局域网…" Foreground="{StaticResource MutedBrush}"
                     FontSize="11" VerticalAlignment="Bottom" Margin="10,0,0,3"/>
        </StackPanel>

        <Grid Grid.Row="1" Margin="0,0,0,10">
          <Grid.ColumnDefinitions>
            <ColumnDefinition Width="*"/>
            <ColumnDefinition Width="Auto"/>
          </Grid.ColumnDefinitions>
          <Grid Grid.Column="0">
            <TextBox x:Name="QuickCodeBox" Height="34" Style="{StaticResource Input}"
                     ToolTip="粘贴连接串，例如 192.168.31.244:8765/TEST7777；也可以只粘贴连接码"/>
            <TextBlock x:Name="QuickCodeHint" Text="把对方发你的连接码（或整条连接串）粘到这里"
                       Foreground="#525C6B" FontSize="12" Margin="12,0,0,0" VerticalAlignment="Center"
                       IsHitTestVisible="False"/>
          </Grid>
          <Button x:Name="QuickConnectButton" Grid.Column="1" Content="连接" Width="88" Height="34"
                  Style="{StaticResource Primary}" Margin="8,0,0,0"/>
        </Grid>

        <Border Grid.Row="2" Background="#0B0E13" CornerRadius="10" BorderBrush="{StaticResource StrokeBrush}"
                BorderThickness="1">
          <Grid>
            <ListBox x:Name="DeviceList" Background="Transparent" BorderThickness="0" Margin="4"
                     ItemContainerStyle="{StaticResource ListItem}"
                     ScrollViewer.HorizontalScrollBarVisibility="Disabled">
              <ListBox.ItemTemplate>
                <DataTemplate>
                  <Grid Margin="2,5">
                    <Grid.ColumnDefinitions>
                      <ColumnDefinition Width="Auto"/>
                      <ColumnDefinition Width="*"/>
                      <ColumnDefinition Width="Auto"/>
                    </Grid.ColumnDefinitions>
                    <Ellipse Grid.Column="0" Width="8" Height="8" Fill="#3ED598" Margin="0,0,10,0"
                             VerticalAlignment="Center"/>
                    <StackPanel Grid.Column="1">
                      <TextBlock Text="{Binding Name}" Foreground="{StaticResource TextBrush}" FontSize="13"
                                 FontWeight="SemiBold"/>
                      <TextBlock Text="{Binding Detail}" Foreground="{StaticResource MutedBrush}" FontSize="11"
                                 FontFamily="Consolas"/>
                    </StackPanel>
                    <TextBlock Grid.Column="2" Text="{Binding Tags}" Foreground="{StaticResource MutedBrush}"
                               FontSize="10" VerticalAlignment="Center"/>
                  </Grid>
                </DataTemplate>
              </ListBox.ItemTemplate>
            </ListBox>

            <StackPanel x:Name="DeviceEmpty" HorizontalAlignment="Center" VerticalAlignment="Center"
                        IsHitTestVisible="False">
              <TextBlock Text="还没有发现在线电脑" HorizontalAlignment="Center" Foreground="#3A4250" FontSize="14"/>
              <TextBlock Text="被控端启动后会自动广播；也可以用上面的连接串直连"
                         HorizontalAlignment="Center" Foreground="#2C333F" FontSize="11" Margin="0,6,0,0"/>
            </StackPanel>
          </Grid>
        </Border>

        <TextBlock Grid.Row="3" Text="双击就能进去；配对过的电脑不会再来问你要连接码"
                   Foreground="{StaticResource MutedBrush}" FontSize="11" Margin="2,8,0,0"/>
      </Grid>

      <!-- 右：上次连接 / 最近连接 / 设置 -->
      <ScrollViewer Grid.Column="1" VerticalScrollBarVisibility="Auto">
        <StackPanel>
          <Border Style="{StaticResource Card}">
            <StackPanel>
              <TextBlock Text="上次连接" Style="{StaticResource Caption}"/>
              <TextBlock x:Name="LastDeviceName" Text="还没连过电脑" Foreground="{StaticResource TextBrush}"
                         FontSize="15" FontWeight="SemiBold" TextTrimming="CharacterEllipsis"/>
              <TextBlock x:Name="LastDeviceInfo" Text="连一次之后这里会出现「一键连接」"
                         Foreground="{StaticResource MutedBrush}" FontSize="11" Margin="0,3,0,10"
                         TextWrapping="Wrap"/>
              <Button x:Name="ReconnectButton" Content="一键连接" Height="34" Style="{StaticResource Primary}"
                      HorizontalAlignment="Stretch" IsEnabled="False"/>
              <Button x:Name="CopyCodeButton" Content="复制连接串" Height="30" Style="{StaticResource Ghost}"
                      HorizontalAlignment="Stretch" Margin="0,8,0,0" IsEnabled="False"
                      ToolTip="复制成 地址:端口/连接码，发到聊天窗口对方粘贴即可直连"/>
            </StackPanel>
          </Border>

          <Border Style="{StaticResource Card}">
            <StackPanel>
              <TextBlock Text="最近连接" Style="{StaticResource Caption}"/>
              <Border Background="#0B0E13" CornerRadius="8" BorderBrush="{StaticResource StrokeBrush}"
                      BorderThickness="1" Height="150">
                <ListBox x:Name="RecentList" Background="Transparent" BorderThickness="0" Margin="4"
                         ItemContainerStyle="{StaticResource ListItem}"
                         ScrollViewer.HorizontalScrollBarVisibility="Disabled">
                  <ListBox.ItemTemplate>
                    <DataTemplate>
                      <Grid Margin="2,4">
                        <Grid.ColumnDefinitions>
                          <ColumnDefinition Width="*"/>
                          <ColumnDefinition Width="Auto"/>
                        </Grid.ColumnDefinitions>
                        <StackPanel Grid.Column="0">
                          <TextBlock Text="{Binding Title}" Foreground="{StaticResource TextBrush}" FontSize="12"
                                     TextTrimming="CharacterEllipsis"/>
                          <TextBlock Text="{Binding Detail}" Foreground="{StaticResource MutedBrush}" FontSize="10"
                                     FontFamily="Consolas"/>
                        </StackPanel>
                        <TextBlock Grid.Column="1" Text="{Binding TimeText}" Foreground="{StaticResource MutedBrush}"
                                   FontSize="10" VerticalAlignment="Center" Margin="8,0,0,0"/>
                      </Grid>
                    </DataTemplate>
                  </ListBox.ItemTemplate>
                </ListBox>
              </Border>
              <TextBlock Text="双击直接重连" Foreground="{StaticResource MutedBrush}" FontSize="10" Margin="2,6,0,0"/>
            </StackPanel>
          </Border>

          <Border Style="{StaticResource Card}">
            <StackPanel>
              <TextBlock Text="启动行为" Style="{StaticResource Caption}"/>
              <Grid x:Name="AutoConnectRow" Background="Transparent" Cursor="Hand">
                <Grid.ColumnDefinitions>
                  <ColumnDefinition Width="*"/>
                  <ColumnDefinition Width="Auto"/>
                </Grid.ColumnDefinitions>
                <StackPanel Grid.Column="0">
                  <TextBlock Text="启动时自动连上次的电脑" Foreground="{StaticResource TextBrush}" FontSize="13"/>
                  <TextBlock Text="被控端没开时会静默失败，停在设备页" Foreground="{StaticResource MutedBrush}"
                             FontSize="10" TextWrapping="Wrap"/>
                </StackPanel>
                <ToggleButton Grid.Column="1" x:Name="AutoConnectSwitch" Style="{StaticResource Switch}"
                              IsChecked="True" VerticalAlignment="Center"/>
              </Grid>
            </StackPanel>
          </Border>
        </StackPanel>
      </ScrollViewer>
      </Grid>
    </Grid>
  </Grid>

  <!-- ═══════════ 状态栏 ═══════════ -->
  <Border Grid.Row="2" x:Name="StatusBar" Background="#0F141C" BorderBrush="{StaticResource StrokeBrush}"
          BorderThickness="0,1,0,0" Padding="14,6">
    <Grid>
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="*"/>
        <ColumnDefinition Width="Auto"/>
      </Grid.ColumnDefinitions>

      <StackPanel Grid.Column="0" Orientation="Horizontal" VerticalAlignment="Center">
        <Ellipse x:Name="StatusDot" Width="8" Height="8" Fill="#5A6373" Margin="0,0,8,0"/>
        <TextBlock x:Name="StatusText" Text="未连接" Foreground="{StaticResource MutedBrush}" FontSize="12"/>
      </StackPanel>

      <!-- 每格都给死宽度：这几行文字随时在变（分辨率带 ↦ 编码尺寸、RTT/画面/输入是 0~4 位数字、
           帧率 1~3 位、码率 Kbps↔Mbps），跟着内容走就会让右边整排来回跳，前面几格也跟着抖。 -->
      <StackPanel Grid.Column="2" Orientation="Horizontal" VerticalAlignment="Center">
        <Border Background="#1B2431" CornerRadius="6" Padding="9,3" Margin="0,0,6,0">
          <TextBlock x:Name="ResolutionText" Text="—" Foreground="#B7C2D4" FontSize="11.5" Width="142"
                     TextAlignment="Left" TextTrimming="CharacterEllipsis"
                     FontFamily="Consolas"/>
        </Border>
        <Border Background="#1B2431" CornerRadius="6" Padding="9,3" Margin="0,0,6,0">
          <TextBlock x:Name="LatencyText" Text="—" Foreground="#B7C2D4" FontSize="11.5" Width="218"
                     TextAlignment="Left" TextTrimming="CharacterEllipsis"
                     FontFamily="Consolas"/>
        </Border>
        <Border Background="#1B2431" CornerRadius="6" Padding="9,3" Margin="0,0,6,0">
          <TextBlock x:Name="CodecText" Text="—" Foreground="#8FA3BF" FontSize="11.5" Width="74"
                     TextAlignment="Left" TextTrimming="CharacterEllipsis"
                     FontFamily="Consolas"/>
        </Border>
        <Border Background="#1B2431" CornerRadius="6" Padding="9,3" Margin="0,0,6,0">
          <TextBlock x:Name="FpsText" Text="—" Foreground="#B7C2D4" FontSize="11.5" Width="132"
                     TextAlignment="Left" TextTrimming="CharacterEllipsis"
                     FontFamily="Consolas"/>
        </Border>
        <Border Background="#1B2431" CornerRadius="6" Padding="9,3">
          <TextBlock x:Name="BitrateText" Text="—" Foreground="#B7C2D4" FontSize="11.5" Width="74"
                     TextAlignment="Left" TextTrimming="CharacterEllipsis"
                     FontFamily="Consolas"/>
        </Border>
        <Border Background="#1B2431" CornerRadius="6" Padding="9,3" Margin="6,0,0,0">
          <TextBlock x:Name="KeyText" Text="键盘 未接管" Foreground="#B7C2D4" FontSize="11.5" Width="138"
                     TextAlignment="Left" TextTrimming="CharacterEllipsis"
                     FontFamily="Consolas"/>
        </Border>
      </StackPanel>
    </Grid>
  </Border>

  <!-- ═══════════ 版本闸门：两端版本不一致时盖住整个窗口，更新完之前不让人进去 ═══════════ -->
  <Grid x:Name="VersionGate" Grid.RowSpan="3" Grid.ColumnSpan="5"
        Background="#E6080C12" Visibility="Collapsed">
    <Border Width="520" Background="#111823" BorderBrush="#26303F" BorderThickness="1"
            CornerRadius="14" Padding="22,20" HorizontalAlignment="Center" VerticalAlignment="Center">
      <StackPanel>
        <StackPanel Orientation="Horizontal">
          <Border Width="36" Height="36" CornerRadius="11" Background="#2B2016" BorderBrush="#4A3A22"
                  BorderThickness="1">
            <TextBlock Text="&#x21C5;" Foreground="#F0B429" FontSize="17" FontWeight="Bold"
                       HorizontalAlignment="Center" VerticalAlignment="Center"/>
          </Border>
          <StackPanel Margin="12,0,0,0" VerticalAlignment="Center">
            <TextBlock x:Name="GateTitle" Text="两端版本不一致" Foreground="{StaticResource TextBrush}"
                       FontSize="16" FontWeight="SemiBold"/>
            <TextBlock x:Name="GateSubtitle" Text="" Foreground="#7E8A9C" FontSize="11.5" Margin="0,3,0,0"/>
          </StackPanel>
        </StackPanel>

        <Border Background="#141B26" BorderBrush="#1F2938" BorderThickness="1" CornerRadius="9"
                Padding="13,11" Margin="0,16,0,0">
          <StackPanel>
            <TextBlock x:Name="GateBody" Text="" TextWrapping="Wrap" Foreground="#C4CEDD" FontSize="12.5"
                       LineHeight="21"/>
            <TextBlock x:Name="GateDetail" Text="" TextWrapping="Wrap" Foreground="#6B768A" FontSize="11.5"
                       Margin="0,8,0,0" LineHeight="18"/>
          </StackPanel>
        </Border>

        <Border x:Name="GateNotice" Visibility="Collapsed" Background="#241418" BorderBrush="#4A2028"
                BorderThickness="1" CornerRadius="9" Padding="13,10" Margin="0,10,0,0">
          <TextBlock x:Name="GateNoticeText" Text="" TextWrapping="Wrap" Foreground="#FF9A9A"
                     FontSize="12" LineHeight="19"/>
        </Border>

        <StackPanel Orientation="Horizontal" HorizontalAlignment="Right" Margin="0,18,0,0">
          <Button x:Name="GateLaterButton" Content="仍然使用旧版连接" Style="{StaticResource Ghost}"
                  Height="32" Margin="0,0,10,0" Visibility="Collapsed"
                  ToolTip="只在自动更新失败后出现；版本不一致随时可能出怪问题"/>
          <Button x:Name="GateDisconnectButton" Content="断开" Style="{StaticResource Ghost}" Height="32"
                  Margin="0,0,10,0"/>
          <Button x:Name="GateUpdateButton" Content="立即更新" Style="{StaticResource Primary}" Height="32"/>
        </StackPanel>
      </StackPanel>
    </Border>
  </Grid>
</Grid>
""";
}